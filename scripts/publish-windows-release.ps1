# Builds, packages, and publishes the Windows app to the shared versioned GitHub
# release — the Windows counterpart of release-macos.sh.
#
# Produces self-contained portable app/CLI ZIPs plus a Velopack installer,
# bundled app/CLI update package, and feed under a fresh dist/ subdirectory.
# Uploads to the shared release, creating the tag/release if needed.
# -BuildOnly produces local artifacts without publishing or changing Git tags.
#
# Signing: pass -CertificateThumbprint to Authenticode-sign the exe with signtool
# before packaging. Without a certificate, pass -AllowUnsigned to make shipping an
# unsigned build an explicit choice rather than a silent default.
#
#   .\scripts\publish-windows-release.ps1 -Version 0.2.0 -AllowUnsigned
#   .\scripts\publish-windows-release.ps1 -Version 0.2.0 -CertificateThumbprint <sha1>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')]
    [string] $Version,

    [string] $CertificateThumbprint,

    [switch] $AllowUnsigned,

    # Build reviewable artifacts without touching Git tags or GitHub releases.
    [switch] $BuildOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Arguments are taken as one explicit array rather than remaining arguments:
# under Windows PowerShell 5.1 the implied CmdletBinding makes pass-through
# flags like -o ambiguous against common parameters (-OutVariable, -OutBuffer).
function Invoke-CheckedCommand {
    param(
        [string] $Command,
        [string[]] $Arguments = @()
    )

    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command failed with exit code $LASTEXITCODE"
    }
}

foreach ($Tool in $(if ($BuildOnly) { @('git') } else { @('gh', 'git') })) {
    if (-not (Get-Command $Tool -ErrorAction SilentlyContinue)) {
        throw "$Tool is required. Install it with: winget install $(if ($Tool -eq 'gh') { 'GitHub.cli' } else { 'Git.Git' })"
    }
}

# Prefer a user-local .NET install (DOTNET_ROOT) over PATH, matching dev setups
# where no machine-wide SDK exists.
$Dotnet = if ($env:DOTNET_ROOT -and (Test-Path "$env:DOTNET_ROOT\dotnet.exe")) {
    "$env:DOTNET_ROOT\dotnet.exe"
} elseif (Get-Command dotnet -ErrorAction SilentlyContinue) {
    (Get-Command dotnet).Source
} else {
    throw 'The .NET SDK is required. Install it from https://dotnet.microsoft.com/download or set DOTNET_ROOT.'
}

if (-not $CertificateThumbprint -and -not $AllowUnsigned) {
    throw 'No -CertificateThumbprint given. Pass -AllowUnsigned to explicitly publish an unsigned build.'
}

if (-not $BuildOnly) { Invoke-CheckedCommand gh @('auth', 'status') }

$RepoRoot = (& git rev-parse --show-toplevel).Trim()
if ($LASTEXITCODE -ne 0 -or -not $RepoRoot) {
    throw 'Run this script from a BotSpeaker Git checkout.'
}

Push-Location $RepoRoot
try {
    $WorkingTreeChanges = @(& git status --porcelain)
    if ($LASTEXITCODE -ne 0) {
        throw 'Unable to inspect the Git working tree.'
    }
    if (-not $BuildOnly -and $WorkingTreeChanges.Count -gt 0) {
        throw 'Commit all release source changes before publishing to GitHub.'
    }

    $ProjectFile = Join-Path $RepoRoot 'Windows\BotSpeaker\BotSpeaker.csproj'
    $ProjectVersion = ([xml](Get-Content -LiteralPath $ProjectFile)).Project.PropertyGroup.Version
    if ($ProjectVersion -ne $Version) {
        throw "BotSpeaker.csproj declares version $ProjectVersion, but you are releasing $Version. Update <Version> and commit first."
    }

    # Fresh staging avoids stale update packages and never deletes a prior build.
    $DistDirectory = Join-Path $RepoRoot ("dist\windows-$Version-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $DistDirectory -Force | Out-Null
    $PublishDirectory = Join-Path $DistDirectory 'windows-publish'

    Invoke-CheckedCommand $Dotnet @(
        'publish', (Join-Path $RepoRoot 'Windows\BotSpeaker'),
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-o', $PublishDirectory, '-nologo'
    )

    $ExePath = Join-Path $PublishDirectory 'BotSpeaker.exe'
    if (-not (Test-Path -LiteralPath $ExePath)) {
        throw "Publish did not produce $ExePath"
    }

    if ($CertificateThumbprint) {
        if (-not (Get-Command signtool -ErrorAction SilentlyContinue)) {
            throw 'signtool is required for signing. Install the Windows SDK or add signtool to PATH.'
        }
        Invoke-CheckedCommand signtool @(
            'sign', '/sha1', $CertificateThumbprint, '/fd', 'SHA256',
            '/tr', 'http://timestamp.digicert.com', '/td', 'SHA256', $ExePath
        )
        $Signature = Get-AuthenticodeSignature -LiteralPath $ExePath
        if ($Signature.Status -ne 'Valid') {
            throw "Signing failed; Authenticode status is $($Signature.Status)."
        }
    }
    else {
        Write-Warning 'Publishing an UNSIGNED build; Windows SmartScreen will warn users who run it.'
    }

    $ZipName = "BotSpeaker-Windows-x64-$Version.zip"
    $ZipPath = Join-Path $DistDirectory $ZipName
    Compress-Archive -LiteralPath $ExePath -DestinationPath $ZipPath -Force

    $ChecksumPath = "$ZipPath.sha256"
    $Hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $ZipPath).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $ChecksumPath -NoNewline -Encoding utf8 -Value "$Hash  $ZipName`n"

    # The botspeaker CLI ships beside the app as its own single-file exe;
    # scripts/install-cli.ps1 downloads this asset by its version-free name.
    $CliProject = Join-Path $RepoRoot 'Windows\BotSpeakerCli'
    $CliVersion = ([xml](Get-Content -LiteralPath (Join-Path $CliProject 'BotSpeakerCli.csproj'))).Project.PropertyGroup.Version
    if ($CliVersion -ne $Version) {
        throw "BotSpeakerCli.csproj declares version $CliVersion, but you are releasing $Version. Update <Version> and commit first."
    }
    $CliPublishDirectory = Join-Path $DistDirectory 'windows-cli-publish'
    Invoke-CheckedCommand $Dotnet @(
        'publish', $CliProject,
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-o', $CliPublishDirectory, '-nologo'
    )
    $CliExePath = Join-Path $CliPublishDirectory 'botspeaker-cli.exe'
    if (-not (Test-Path -LiteralPath $CliExePath)) {
        throw "Publish did not produce $CliExePath"
    }
    if ($CertificateThumbprint) {
        Invoke-CheckedCommand signtool @(
            'sign', '/sha1', $CertificateThumbprint, '/fd', 'SHA256',
            '/tr', 'http://timestamp.digicert.com', '/td', 'SHA256', $CliExePath
        )
    }
    $CliZipName = 'botspeaker-cli-windows-x64.zip'
    $CliZipPath = Join-Path $DistDirectory $CliZipName
    Compress-Archive -LiteralPath $CliExePath -DestinationPath $CliZipPath -Force
    $CliChecksumPath = "$CliZipPath.sha256"
    $CliHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $CliZipPath).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $CliChecksumPath -NoNewline -Encoding utf8 -Value "$CliHash  $CliZipName`n"

    # Bundle the same CLI in the managed app so updates keep both in step.
    Copy-Item -LiteralPath $CliExePath -Destination $PublishDirectory
    Invoke-CheckedCommand $Dotnet @('tool', 'restore')
    $UpdateDirectory = Join-Path $DistDirectory 'velopack'
    $PackArguments = @(
        'tool', 'run', 'vpk', '--', 'pack',
        '--packId', 'BotSpeaker.Windows', '--packVersion', $Version,
        '--packTitle', 'BotSpeaker', '--packAuthors', 'BotSpeaker',
        '--packDir', $PublishDirectory, '--mainExe', 'BotSpeaker.exe',
        '--runtime', 'win-x64', '--channel', 'win',
        '--icon', (Join-Path $RepoRoot 'Windows\BotSpeaker\Assets\BotSpeaker.ico'),
        '--outputDir', $UpdateDirectory
    )
    if ($CertificateThumbprint) {
        # Sign Velopack's setup/updater binaries as well as our executables.
        $PackArguments += @('--signParams', "/sha1 $CertificateThumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256")
    }
    Invoke-CheckedCommand $Dotnet $PackArguments
    $UpdateAssets = @(Get-ChildItem -LiteralPath $UpdateDirectory -File |
        Where-Object { $_.Extension -in @('.exe', '.nupkg', '.json') })
    if (-not ($UpdateAssets.Name -contains 'releases.win.json') -or
        -not ($UpdateAssets.Name -like '*Setup.exe') -or
        -not ($UpdateAssets.Name -like '*-full.nupkg')) {
        throw 'Velopack did not produce the installer, full update package, and release feed.'
    }
    $UploadPaths = @($ZipPath, $ChecksumPath, $CliZipPath, $CliChecksumPath) + @($UpdateAssets.FullName)
    if ($BuildOnly) {
        # Stage Velopack's portable archive with the other ZIPs collected by CI.
        Get-ChildItem -LiteralPath $UpdateDirectory -Filter '*-Portable.zip' -File |
            Copy-Item -Destination $DistDirectory
        Write-Host "Built Windows release artifacts in $DistDirectory (nothing published)."
        return
    }

    $Tag = $Version
    $ReleaseExists = $true
    & gh release view $Tag *> $null
    if ($LASTEXITCODE -ne 0) {
        $ReleaseExists = $false
    }

    if (-not $ReleaseExists) {
        & git ls-remote --exit-code --tags origin "refs/tags/$Tag" *> $null
        if ($LASTEXITCODE -ne 0) {
            & git show-ref --verify --quiet "refs/tags/$Tag"
            if ($LASTEXITCODE -ne 0) {
                Invoke-CheckedCommand git @('tag', '-a', $Tag, '-m', "BotSpeaker $Version")
            }
            Invoke-CheckedCommand git @('push', 'origin', $Tag)
        }

        Invoke-CheckedCommand gh @(
            'release', 'create', $Tag,
            '--verify-tag',
            '--title', "BotSpeaker $Version",
            '--notes', "Cross-platform BotSpeaker release. See the attached assets for macOS and Windows downloads.`n`nInstall or update the macOS command line tool:`n`n``````sh`ncurl -fsSL https://raw.githubusercontent.com/DJBen/BotSpeaker/main/scripts/install-cli.sh | bash`n```````n`nInstall or update the Windows command line tool:`n`n``````powershell`nirm https://raw.githubusercontent.com/DJBen/BotSpeaker/main/scripts/install-cli.ps1 | iex`n``````"
        )
    }

    & git fetch --quiet origin "refs/tags/$Tag`:refs/tags/$Tag" 2> $null
    $TagCommit = (& git rev-list -n 1 $Tag).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to resolve release tag $Tag"
    }
    $HeadCommit = (& git rev-parse HEAD).Trim()
    if ($TagCommit -ne $HeadCommit) {
        throw "$Tag points to $TagCommit, but this checkout is $HeadCommit. Check out the release tag before uploading assets."
    }

    $AssetNames = @(& gh release view $Tag --json assets --jq '.assets[].name')
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to inspect GitHub release $Tag"
    }

    foreach ($Asset in @($UploadPaths | ForEach-Object { Split-Path -Leaf $_ })) {
        if ($AssetNames -contains $Asset) {
            throw "GitHub release $Tag already contains $Asset; refusing to overwrite it."
        }
    }

    # Upload payloads before the feed, so clients never see a feed pointing at
    # packages that have not finished uploading.
    $FeedPath = Join-Path $UpdateDirectory 'releases.win.json'
    Invoke-CheckedCommand gh (@('release', 'upload', $Tag) + @($UploadPaths | Where-Object { $_ -ne $FeedPath }))
    Invoke-CheckedCommand gh @('release', 'upload', $Tag, $FeedPath)
    Write-Host "Published Windows installer, update packages, portable app, and CLI to GitHub release $Tag."
}
finally {
    Pop-Location
}
