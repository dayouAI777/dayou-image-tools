#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [Parameter(Mandatory)]
    [string]$Package,
    [string]$Installer,
    [switch]$PushSource
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = 'dayouAI777/daya-image-viewer'
$gitUrl = "https://gitee.com/$repo.git"
$releases = "https://gitee.com/api/v5/repos/$repo/releases"
$root = Split-Path $PSScriptRoot -Parent
$tag = "v$Version"
$packageFile = Get-Item -LiteralPath $Package
$expectedName = "dayou-image-tools-$tag.dayouupdate"
if ($packageFile.Name -cne $expectedName) { throw "Expected package name: $expectedName" }
$archive = [IO.Compression.ZipFile]::OpenRead($packageFile.FullName)
try {
    $entry = $archive.GetEntry('dayou-update.xml')
    if ($null -eq $entry) { throw 'The update package has no manifest.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    if ($manifest.dayouUpdate.product -ne 'DayouImageTools' -or $manifest.dayouUpdate.version -ne $Version) {
        throw "The update package manifest does not match v$Version."
    }
} finally { $archive.Dispose() }

$assets = @($packageFile)
if ($Installer) {
    $installerFile = Get-Item -LiteralPath $Installer
    if ($installerFile.Name -cne "dayou-image-tools-setup-$tag.exe") { throw 'Unexpected installer filename.' }
    $assets += $installerFile
}
$notes = Get-Content -LiteralPath (Join-Path $root "RELEASE_NOTES_$tag.md") -Raw -Encoding UTF8
$sha = (Get-FileHash -LiteralPath $packageFile.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$body = $notes.TrimEnd() + "`n`nSHA256 ($expectedName): $sha"
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Could not read the source commit.' }
$sourceSetup = git -C $root show HEAD:setup.iss
if ($LASTEXITCODE -ne 0 -or -not ($sourceSetup -cmatch ('^#define MyAppVersion "' + [regex]::Escape($Version) + '"$'))) {
    throw 'Commit the matching source version before publishing.'
}
if ($PushSource -and ((git -C $root rev-parse --is-shallow-repository) -ne 'false')) {
    throw 'Fetch the full source history before pushing to Gitee.'
}

$token = $env:GITEE_RELEASE_TOKEN
if (-not $token) {
    $secure = Read-Host 'Paste the Gitee access token here (input is hidden)' -AsSecureString
    $token = [System.Net.NetworkCredential]::new('', $secure).Password
}
if ($token -cnotmatch '^[0-9A-Za-z_-]{16,256}$') { throw 'The Gitee token format is not valid.' }
$headers = @{ Authorization = "Bearer $token"; Accept = 'application/json' }

function Invoke-GiteeApi {
    param([string]$Method, [string]$Uri, [hashtable]$Body, [hashtable]$Form)
    $parameters = @{
        Method = $Method; Uri = $Uri; Headers = $headers; MaximumRedirection = 0
        SkipHttpErrorCheck = $true; StatusCodeVariable = 'status'; TimeoutSec = 180
    }
    if ($Body) {
        $parameters.Body = $Body | ConvertTo-Json -Compress
        $parameters.ContentType = 'application/json; charset=utf-8'
    }
    if ($Form) { $parameters.Form = $Form }
    $result = Invoke-RestMethod @parameters
    if ($status -eq 404 -and $Method -eq 'GET' -and $Uri -eq "$releases/tags/$tag") { return $null }
    if ($status -lt 200 -or $status -ge 300) {
        throw "Gitee API $Method failed (HTTP $status). Check the repository permissions and token scope."
    }
    return $result
}

if ($PushSource) {
    $env:DAYOU_GITEE_GIT_TOKEN = $token
    $askpass = Join-Path ([IO.Path]::GetTempPath()) ('dayou-gitee-' + [Guid]::NewGuid().ToString('N') + '.cmd')
    try {
        # The helper inherits the token from this process. It is never embedded in the command or file.
        Set-Content -LiteralPath $askpass -Encoding Ascii -Value '@echo %DAYOU_GITEE_GIT_TOKEN%'
        $env:GIT_TERMINAL_PROMPT = '0'
        $env:GIT_ASKPASS = $askpass
        git -C $root -c credential.helper= -c http.sslBackend=openssl -c http.version=HTTP/1.1 push "https://dayouAI777@gitee.com/$repo.git" "HEAD:refs/heads/main"
        if ($LASTEXITCODE -ne 0) { throw 'Gitee source push failed.' }
    } finally {
        Remove-Item Env:DAYOU_GITEE_GIT_TOKEN -ErrorAction SilentlyContinue
        Remove-Item Env:GIT_ASKPASS -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $askpass) { Remove-Item -LiteralPath $askpass }
    }
}

$remote = git -C $root -c http.sslBackend=openssl -c http.version=HTTP/1.1 ls-remote --exit-code $gitUrl refs/heads/main
if ($LASTEXITCODE -ne 0 -or ($remote -split '\s+')[0] -ne $commit) {
    throw 'Gitee main does not match the source commit.'
}

$release = Invoke-GiteeApi -Method GET -Uri "$releases/tags/$tag"
if (-not $release) {
    $release = Invoke-GiteeApi -Method POST -Uri $releases -Body @{
        tag_name = $tag; name = "大有图片工具 $Version"; target_commitish = $commit
        body = $body; prerelease = $true
    }
}
if ([long]$release.id -le 0 -or $release.target_commitish -ne $commit -or -not $release.body.Contains("SHA256 ($expectedName): $sha")) {
    throw "Gitee release $tag already exists with different source or package content."
}

$attachmentApi = "$releases/$($release.id)/attach_files"
$existing = @(Invoke-GiteeApi -Method GET -Uri $attachmentApi)
foreach ($file in $assets) {
    $match = @($existing | Where-Object name -CEQ $file.Name)
    if ($match.Count -gt 1 -or ($match.Count -eq 1 -and [long]$match[0].size -ne $file.Length)) {
        throw "Gitee already has a conflicting attachment named $($file.Name)."
    }
    if ($match.Count -eq 0) {
        if (-not $release.prerelease) { throw 'Attachments are missing from an already public release.' }
        $null = Invoke-GiteeApi -Method POST -Uri $attachmentApi -Form @{ file = $file }
    }
    $download = "https://gitee.com/$repo/releases/download/$tag/$($file.Name)"
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('dayou-gitee-verify-' + [Guid]::NewGuid().ToString('N'))
    try {
        Invoke-WebRequest -Uri $download -OutFile $scratch -TimeoutSec 180
        $actual = (Get-FileHash -LiteralPath $scratch -Algorithm SHA256).Hash
        $expected = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        if ($actual -ne $expected) { throw "The public download failed SHA-256 verification: $($file.Name)" }
    } finally {
        if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch }
    }
}

if ($release.prerelease) {
    $null = Invoke-GiteeApi -Method PATCH -Uri "$releases/$($release.id)" -Body @{ prerelease = $false }
}
$latest = Invoke-RestMethod -Uri "$releases/latest" -MaximumRedirection 0 -TimeoutSec 20
if ($latest.tag_name -ne $tag -or $latest.prerelease) { throw "Gitee latest does not point to $tag." }
Write-Output "Published: https://gitee.com/$repo/releases/tag/$tag"
