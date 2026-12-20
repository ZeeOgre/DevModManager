$ErrorActionPreference = 'Stop'
$testRoot = Join-Path $env:LOCALAPPDATA ("VSCode\Codex\dmm-push-tag-tests\" + [guid]::NewGuid().ToString('N'))
$repo = Join-Path $testRoot 'repo'
$remote = Join-Path $testRoot 'remote.git'
$scriptPath = Join-Path $PSScriptRoot '..\push-tag.ps1'
$notesPath = Join-Path $PSScriptRoot '..\Get-ReleaseNotes.ps1'
$shell = (Get-Process -Id $PID).Path

function Invoke-Git([string[]] $GitArgs) {
	$previous = $ErrorActionPreference
	try {
		$ErrorActionPreference = 'Continue'
		$output = & git @GitArgs 2>&1
		$code = $LASTEXITCODE
	} finally { $ErrorActionPreference = $previous }
	if ($code -ne 0) { throw "git $($GitArgs -join ' ') failed: $($output -join "`n")" }
	return ($output -join "`n")
}

function Invoke-Release([switch] $Preflight) {
	$previous = $ErrorActionPreference
	try {
		$ErrorActionPreference = 'Continue'
		[string[]] $extra = if ($Preflight) { '-Preflight' }
		$output = & $shell -NoProfile -File $scriptPath -AutoCommit -RepoRoot $repo @extra 2>&1
		$code = $LASTEXITCODE
	} finally { $ErrorActionPreference = $previous }
	return @{ ExitCode = $code; Output = ($output -join "`n") }
}

try {
	New-Item -ItemType Directory -Path $repo -Force | Out-Null
	Invoke-Git @('init', '--bare', $remote) | Out-Null
	Invoke-Git @('init', '-b', 'main', $repo) | Out-Null
	Invoke-Git @('-C', $repo, 'config', 'user.name', 'Release Test') | Out-Null
	Invoke-Git @('-C', $repo, 'config', 'user.email', 'release-test@example.invalid') | Out-Null
	Invoke-Git @('-C', $repo, 'remote', 'add', 'origin', $remote) | Out-Null
	New-Item -ItemType Directory -Path (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties'), (Join-Path $repo 'DMM.Tests\Unit'), (Join-Path $repo 'scripts') -Force | Out-Null
	Copy-Item $notesPath (Join-Path $repo 'scripts\Get-ReleaseNotes.ps1')
	Set-Content (Join-Path $repo '.gitignore') 'push-tag-debug-*.log'
	Set-Content (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties\version.txt') '1.0.0'
	Set-Content (Join-Path $repo 'CHANGELOG.md') "## Version 1.0.0`n- Original release."
	Set-Content (Join-Path $repo 'DMM.Tests\Unit\New Tests.cs') 'original'
	Invoke-Git @('-C', $repo, 'add', '--all') | Out-Null
	Invoke-Git @('-C', $repo, 'commit', '-m', 'Initial') | Out-Null
	Invoke-Git @('-C', $repo, 'tag', '-a', 'v1.0.0', '-m', 'Original') | Out-Null
	Invoke-Git @('-C', $repo, 'push', '-u', 'origin', 'HEAD', '--tags') | Out-Null
	$originalHead = Invoke-Git @('-C', $repo, 'rev-parse', 'HEAD')

	Set-Content (Join-Path $repo 'DMM.Tests\Unit\New Tests.cs') 'test changes'
	Set-Content (Join-Path $repo 'Directory.Packages.props') 'packages'
	Set-Content (Join-Path $repo 'README.md') 'readme'
	Set-Content (Join-Path $repo 'THIRD_PARTY_NOTICES.md') 'notices'
	$result = Invoke-Release -Preflight
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'Release notes validation failed for 1\.0\.1' -or $result.Output -notmatch 'Add release notes for 1\.0\.1') { throw "Preflight should explain which notes are missing: $($result.Output)" }
	$result = Invoke-Release
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'Release notes validation failed for 1\.0\.1') { throw "Missing release notes should fail: $($result.Output)" }
	if ((Get-Content (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties\version.txt') -Raw).Trim() -ne '1.0.0') { throw 'Missing notes changed the version.' }
	if ((Invoke-Git @('-C', $repo, 'rev-parse', 'HEAD')) -ne $originalHead) { throw 'Missing notes created a commit.' }

	Add-Content (Join-Path $repo 'CHANGELOG.md') "`n## Version 1.0.1`n- Test release."
	Set-Content (Join-Path $repo 'unrelated.txt') 'do not commit'
	$result = Invoke-Release -Preflight
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'AutoCommit refused') { throw "Preflight must reject unexpected files: $($result.Output)" }
	$result = Invoke-Release
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'AutoCommit refused') { throw "Unexpected files must be rejected: $($result.Output)" }
	Remove-Item -LiteralPath (Join-Path $repo 'unrelated.txt')

	$result = Invoke-Release -Preflight
	if ($result.ExitCode -ne 0 -or $result.Output -notmatch 'preflight passed') { throw "Valid preflight failed: $($result.Output)" }
	if ((Invoke-Git @('-C', $repo, 'rev-parse', 'HEAD')) -ne $originalHead) { throw 'Preflight created a commit.' }
	if ((Get-Content (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties\version.txt') -Raw).Trim() -ne '1.0.0') { throw 'Preflight changed the version.' }
	if (Invoke-Git @('-C', $repo, 'tag', '--list', 'v1.0.1')) { throw 'Preflight created a tag.' }

	$result = Invoke-Release
	if ($result.ExitCode -ne 0) { throw "Release failed: $($result.Output)" }
	if ((Get-Content (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties\version.txt') -Raw).Trim() -ne '1.0.1') { throw 'Release did not bump version.' }
	$localTag = Invoke-Git @('-C', $repo, 'rev-parse', 'refs/tags/v1.0.1')
	$remoteTag = (Invoke-Git @('--git-dir', $remote, 'rev-parse', 'refs/tags/v1.0.1'))
	if ($localTag -ne $remoteTag) { throw 'Local and remote tags do not match.' }
	$localHead = Invoke-Git @('-C', $repo, 'rev-parse', 'HEAD')
	$remoteHead = Invoke-Git @('--git-dir', $remote, 'rev-parse', 'refs/heads/main')
	if ($localHead -ne $remoteHead) { throw 'Release commit was not pushed.' }

	$result = Invoke-Release -Preflight
	if ($result.ExitCode -ne 0 -or $result.Output -notmatch 'preflight passed') { throw "Preflight should allow a clean repeated release: $($result.Output)" }
	$result = Invoke-Release
	if ($result.ExitCode -ne 0 -or $result.Output -notmatch 'no release needed') { throw "Repeating a release should be a no-op: $($result.Output)" }
	if ((Invoke-Git @('-C', $repo, 'rev-parse', 'HEAD')) -ne $localHead) { throw 'Repeated release created a commit.' }
	if ((Get-Content (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties\version.txt') -Raw).Trim() -ne '1.0.1') { throw 'Repeated release changed the version.' }

	Invoke-Git @('--git-dir', $remote, 'update-ref', '-d', 'refs/tags/v1.0.1') | Out-Null
	$result = Invoke-Release
	if ($result.ExitCode -ne 0 -or $result.Output -notmatch 'Pushed existing tag') { throw "Retry should push the existing tag: $($result.Output)" }
	if ((Invoke-Git @('--git-dir', $remote, 'rev-parse', 'refs/tags/v1.0.1')) -ne $localTag) { throw 'Retry did not restore the original tag.' }

	Invoke-Git @('--git-dir', $remote, 'update-ref', 'refs/tags/v1.0.1', $originalHead) | Out-Null
	$result = Invoke-Release
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'does not match the local tag') { throw "A mismatched existing tag must fail: $($result.Output)" }
	Invoke-Git @('--git-dir', $remote, 'update-ref', 'refs/tags/v1.0.1', $localTag) | Out-Null

	Add-Content (Join-Path $repo 'CHANGELOG.md') "`n## Version 1.0.2`n- Another release."
	Invoke-Git @('-C', $repo, 'remote', 'set-url', 'origin', (Join-Path $testRoot 'missing.git')) | Out-Null
	$result = Invoke-Release
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'Failed to push release commit') { throw "Failed commit push must stop the release: $($result.Output)" }
	$tags = Invoke-Git @('--git-dir', $remote, 'tag', '--list', 'v1.0.2')
	if ($tags) { throw 'Tag was pushed after the commit push failed.' }

	Invoke-Git @('-C', $repo, 'remote', 'set-url', 'origin', $remote) | Out-Null
	Invoke-Git @('--git-dir', $remote, 'update-ref', 'refs/tags/v1.0.3', $originalHead) | Out-Null
	Add-Content (Join-Path $repo 'CHANGELOG.md') "`n## Version 1.0.3`n- Conflicting release."
	$result = Invoke-Release
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'Failed to push tag v1\.0\.3') { throw "Conflicting remote tags must fail: $($result.Output)" }
	if ((Invoke-Git @('--git-dir', $remote, 'rev-parse', 'refs/tags/v1.0.3')) -ne $originalHead) { throw 'Conflicting remote tag was overwritten.' }

	Set-Content (Join-Path $repo 'DMM.Standalone.DependencyChecker\Properties\version.txt') '1.0.4'
	Add-Content (Join-Path $repo 'CHANGELOG.md') "`n## Version 1.0.4`n- New version release."
	Invoke-Git @('-C', $repo, 'remote', 'set-url', 'origin', (Join-Path $testRoot 'missing.git')) | Out-Null
	$result = Invoke-Release
	if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'Failed to push release commit') { throw "A new version must not push its tag when the commit push fails: $($result.Output)" }
	if (Invoke-Git @('--git-dir', $remote, 'tag', '--list', 'v1.0.4')) { throw 'New version tag was pushed after its commit push failed.' }
	$newHead = Invoke-Git @('-C', $repo, 'rev-parse', 'HEAD')
	Invoke-Git @('-C', $repo, 'remote', 'set-url', 'origin', $remote) | Out-Null
	$result = Invoke-Release
	if ($result.ExitCode -ne 0 -or $result.Output -notmatch 'Pushed existing tag') { throw "New version retry failed: $($result.Output)" }
	if ((Invoke-Git @('--git-dir', $remote, 'rev-parse', 'refs/heads/main')) -ne $newHead) { throw 'New version retry did not push the commit.' }
	if ((Invoke-Git @('--git-dir', $remote, 'rev-parse', 'refs/tags/v1.0.4')) -ne (Invoke-Git @('-C', $repo, 'rev-parse', 'refs/tags/v1.0.4'))) { throw 'New version retry did not push the tag.' }
	Write-Host 'All push-tag tests passed.'
}
finally {
	if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
}
