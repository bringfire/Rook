param(
    [switch]$SkipBuiltPayloadCheck,
    [ValidateSet('1', '2')]
    [string]$PrimeRuntimeSchemaVersion = '2'
)

$ErrorActionPreference = 'Stop'

$TestRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent (Split-Path -Parent $TestRoot)
$InstallerScript = Join-Path $RepoRoot 'installer\RookSetup.iss'
$InstallerCode = Join-Path $RepoRoot 'installer\RookSetupCode.inc'
$BuildReleaseSkill = Join-Path $RepoRoot '.agents\skills\build-release\SKILL.md'
$IssSourcePaths = Join-Path $RepoRoot '.agents\skills\build-release\references\iss-source-paths.md'
$ClaudeBuildReleaseSkill = Join-Path $RepoRoot '.claude\skills\build-release\SKILL.md'
$ClaudeIssSourcePaths = Join-Path $RepoRoot '.claude\skills\build-release\references\iss-source-paths.md'
$VersionLocations = Join-Path $RepoRoot '.agents\skills\build-release\references\version-locations.md'
$ClaudeVersionLocations = Join-Path $RepoRoot '.claude\skills\build-release\references\version-locations.md'
$BuildingDoc = Join-Path $RepoRoot 'BUILDING.md'
$PostInstallScript = Join-Path $RepoRoot 'installer\post_install.py'
$DoctorScript = Join-Path $RepoRoot 'mcp_server\src\rook\doctor.py'
$BuildNativeScript = Join-Path $RepoRoot 'build_native.ps1'
$ReleaseArtifactValidator = Join-Path $RepoRoot 'scripts\validate-release-artifacts.ps1'
$CompanionNet8RuntimeConfig = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.runtimeconfig.json'
$CompanionNet7RuntimeConfig = Join-Path $RepoRoot 'src\Rook\bin\Release\net7.0\Rook.runtimeconfig.json'
$CompanionNet8Rhp = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\Rook.rhp'
$CompanionNet8RookCadDll = Join-Path $RepoRoot 'src\Rook\bin\Release\net8.0\RookCad.dll'
$CompanionNet7Rhp = Join-Path $RepoRoot 'src\Rook\bin\Release\net7.0\Rook.rhp'
$CompanionNet48Rhp = Join-Path $RepoRoot 'src\Rook\bin\Release\net48\Rook.rhp'
$CompanionNet48RookBimDll = Join-Path $RepoRoot 'src\Rook\bin\Release\net48\RookBim.dll'
$CompanionNet48WebView2Core = Join-Path $RepoRoot 'src\Rook\bin\Release\net48\Microsoft.Web.WebView2.Core.dll'
$CompanionNet48WebView2Loader = Join-Path $RepoRoot 'src\Rook\bin\Release\net48\runtimes\win-x64\native\WebView2Loader.dll'
$Gh2OutputDir = Join-Path $RepoRoot 'src\Rook.Gh2\bin\Release\net8.0-windows'
$GhMediaOutputDir = Join-Path $RepoRoot 'src\Rook.GhMedia\bin\Release\net8.0-windows'
$Gh2KnowledgeManifest = Join-Path $RepoRoot 'knowledge\gh2\manifest.json'
$FfmpegValidationScript = Join-Path $RepoRoot 'scripts\validate-ffmpeg-bundle.ps1'
$FfmpegBuildScript = Join-Path $RepoRoot 'scripts\ffmpeg\build-rook-ffmpeg.ps1'
$FfmpegConfigureRecipe = Join-Path $RepoRoot 'scripts\ffmpeg\rook-ffmpeg-configure.txt'
$ReleaseWorkflow = Join-Path $RepoRoot '.github\workflows\release.yml'

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Assert-Contains {
    param(
        [string]$Text,
        [string]$Expected,
        [string]$Message
    )

    Assert-True -Condition $Text.Contains($Expected) -Message $Message
}

function Assert-NotContains {
    param(
        [string]$Text,
        [string]$Unexpected,
        [string]$Message
    )

    Assert-True -Condition (-not $Text.Contains($Unexpected)) -Message $Message
}

function Assert-FfmpegInstallerLine {
    param(
        [string]$FileName
    )

    $sourcePrefix = "Source: `"{#FfmpegDir}\$FileName`""
    $matchingLines = @(Get-Content -Path $InstallerScript | Where-Object { $_ -like "$sourcePrefix*" })

    Assert-True -Condition ($matchingLines.Count -eq 2) -Message "Installer must include bundled FFmpeg source lines for both Rhino 8 and Rhino 9 for $FileName; found $($matchingLines.Count)."

    foreach ($line in $matchingLines) {
        Assert-Contains -Text $line -Expected $sourcePrefix -Message "Installer FFmpeg line must use the bundled source path for $FileName."
        Assert-Contains -Text $line -Expected 'Flags: ignoreversion' -Message "Installer FFmpeg line must use ignoreversion for $FileName."
        Assert-Contains -Text $line -Expected 'uninsneveruninstall' -Message "Installer FFmpeg line must use uninsneveruninstall for $FileName."
        Assert-NotContains -Text $line -Unexpected 'skipifsourcedoesntexist' -Message "Release installer must fail packaging when bundled FFmpeg payload file is missing: $FileName."
    }
    Assert-True -Condition ((@($matchingLines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\ffmpeg"*Components: plugins\rhino8*' })).Count -eq 1) -Message "Installer must stage FFmpeg $FileName for Rhino 8."
    Assert-True -Condition ((@($matchingLines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\ffmpeg"*Components: plugins\rhino9*' })).Count -eq 1) -Message "Installer must stage FFmpeg $FileName for Rhino 9."
}

function Test-InstallerPackagesMultiRuntimeCompanionPayloads {
    $content = Get-Content -Path $InstallerScript -Raw

    Assert-Contains -Text $content -Expected '#define CompanionNet8Dir RepoRoot + "\src\Rook\bin\Release\net8.0"' -Message 'Installer must define the net8.0 companion output for Rhino.Inside/Revit .NET 8 hosts.'
    Assert-Contains -Text $content -Expected '#define CompanionNet7Dir RepoRoot + "\src\Rook\bin\Release\net7.0"' -Message 'Installer must define the net7.0 companion output.'
    Assert-Contains -Text $content -Expected '#define CompanionNet48Dir RepoRoot + "\src\Rook\bin\Release\net48"' -Message 'Installer must define the net48 companion output for Rhino.Inside/Revit .NET Framework hosts.'
    Assert-Contains -Text $content -Expected '#define CompanionGh2Dir RepoRoot + "\src\Rook.Gh2\bin\Release\net8.0-windows"' -Message 'Installer must define the GH2 build output.'
    Assert-Contains -Text $content -Expected '#define GhMediaDir RepoRoot + "\src\Rook.GhMedia\bin\Release\net8.0-windows"' -Message 'Installer must define the GhMedia build output.'

    foreach ($runtime in @('net8.0', 'net7.0', 'net48')) {
        Assert-Contains -Text $content -Expected "DestDir: `"{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\$runtime`"" -Message "Installer must stage the Rhino 8 companion into the $runtime runtime subfolder."
    }
    Assert-Contains -Text $content -Expected 'DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0"' -Message 'Installer must stage the Rhino 9 companion into the net8.0 runtime subfolder.'
    Assert-Contains -Text $content -Expected 'DestDir: "{userappdata}\Grasshopper\Libraries\.rook-stage\Rook.GhMedia"' -Message 'Installer must stage Rook.GhMedia into the Grasshopper Libraries stage directory.'

    Assert-Contains -Text $content -Expected 'Source: "{#CompanionNet8Dir}\Rook.rhp"' -Message 'Installer must package the net8.0 Rook.rhp payload.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionNet7Dir}\Rook.rhp"' -Message 'Installer must package the net7.0 fallback Rook.rhp payload.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionNet48Dir}\Rook.rhp"' -Message 'Installer must package the net48 Rook.rhp payload.'

    Assert-Contains -Text $content -Expected '{#CompanionNet8Dir}\Rook.deps.json' -Message 'Installer must package Rook.deps.json for the net8.0 companion.'
    Assert-Contains -Text $content -Expected '{#CompanionNet8Dir}\Rook.runtimeconfig.json' -Message 'Installer must package Rook.runtimeconfig.json for the net8.0 companion.'
    Assert-Contains -Text $content -Expected '{#CompanionNet8Dir}\runtimes\*' -Message 'Installer must package net8.0 companion runtime assets.'
    Assert-Contains -Text $content -Expected '{#CompanionNet7Dir}\Rook.deps.json' -Message 'Installer must package Rook.deps.json for the net7.0 companion.'
    Assert-Contains -Text $content -Expected '{#CompanionNet7Dir}\Rook.runtimeconfig.json' -Message 'Installer must package Rook.runtimeconfig.json for the net7.0 companion.'
    Assert-Contains -Text $content -Expected '{#CompanionNet7Dir}\runtimes\*' -Message 'Installer must package net7.0 companion runtime assets.'
    Assert-Contains -Text $content -Expected '{#CompanionNet48Dir}\Rook.rhp' -Message 'Installer must package the net48 companion RHP.'
    Assert-Contains -Text $content -Expected '{#CompanionNet48Dir}\*.dll' -Message 'Installer must package net48 companion dependency DLLs.'
    Assert-Contains -Text $content -Expected '{#CompanionNet48Dir}\runtimes\*' -Message 'Installer must package net48 companion runtime assets.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionGh2Dir}\Rook.Gh2.dll"' -Message 'Installer must package Rook.Gh2.dll for Rhino 9.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionGh2Dir}\Rook.Gh2.deps.json"' -Message 'Installer must package Rook.Gh2.deps.json for Rhino 9.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionGh2Dir}\Rook.Gh2.Reader.dll"' -Message 'Installer must package Rook.Gh2.Reader.dll for Rhino 9.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionGh2Dir}\Rook.Gh2.Support.dll"' -Message 'Installer must package Rook.Gh2.Support.dll for Rhino 9.'
    Assert-Contains -Text $content -Expected 'Source: "{#CompanionGh2Dir}\Rook.Gh2.GraphRoots.dll"' -Message 'Installer must package Rook.Gh2.GraphRoots.dll for Rhino 9.'
    $r9ManagedLine = @($content -split '\r?\n' | Where-Object {
        $_ -like 'Source: "{#CompanionNet8Dir}\*.dll"; DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\net8.0";*'
    })
    Assert-True -Condition ($r9ManagedLine.Count -eq 1) -Message "Expected exactly one Rhino 9 net8.0 wildcard DLL row; found $($r9ManagedLine.Count)."
    $excludesMatch = [regex]::Match($r9ManagedLine[0], 'Excludes:\s*"([^"]+)"')
    Assert-True -Condition $excludesMatch.Success -Message "Rhino 9 net8.0 wildcard row must specify Excludes: `"$($r9ManagedLine[0])`""
    $actualExcludes = @($excludesMatch.Groups[1].Value -split ',' | ForEach-Object { $_.Trim() })
    Assert-True -Condition (@($actualExcludes | Where-Object { [string]::IsNullOrWhiteSpace($_) }).Count -eq 0) -Message "Rhino 9 net8.0 Excludes list contains empty entry: $($excludesMatch.Groups[1].Value)"
    $expectedExcludes = @(
        'RevitAPI.dll', 'RevitAPIUI.dll', 'RevitAPIIFC.dll', 'RevitAPISteel.dll', 'RevitAPIMacros.dll',
        'RevitAddInUtility.dll', 'RhinoInside.Revit.dll', 'RhinoInside.Revit.AddIn.dll',
        'RhinoInside.Revit.External.dll', 'RhinoInside.Revit.Native.dll', 'UIFramework.dll',
        'accoremgd.dll', 'acdbmgd.dll', 'acdbmgdbrep.dll', 'acmgd.dll',
        'accui.dll', 'acdx.dll', 'acmr.dll', 'acseamless.dll', 'actcmgd.dll',
        'acwindows.dll', 'aduimgd.dll', 'aduipalettes.dll', 'adwindows.dll'
    )
    $sortedActualExcludes = @($actualExcludes | Sort-Object -CaseSensitive)
    $sortedExpectedExcludes = @($expectedExcludes | Sort-Object -CaseSensitive)
    Assert-True -Condition (($sortedActualExcludes -join '|') -ceq ($sortedExpectedExcludes -join '|')) -Message "Rhino 9 net8.0 Excludes tokens mismatch. Expected: [$($sortedExpectedExcludes -join ', ')], actual: [$($sortedActualExcludes -join ', ')]"
    foreach ($contractName in @('examined-types-table.json', 'limits.json', 'refusal-codes.json')) {
        Assert-Contains -Text $content -Expected "Source: `"{#CompanionGh2Dir}\gh2-contracts\$contractName`"" -Message "Installer must package GH2 contract $contractName for Rhino 9."
    }
    Assert-Contains -Text $content -Expected 'Source: "{#GhMediaDir}\Rook.GhMedia.gha"' -Message 'Installer must package Rook.GhMedia.gha.'
    Assert-Contains -Text $content -Expected 'Source: "{#GhMediaDir}\Rook.GhMedia.deps.json"' -Message 'Installer must package Rook.GhMedia.deps.json.'
    Assert-Contains -Text $content -Expected 'Source: "{#KnowledgeDir}\gh2\*"' -Message 'Installer must package GH2 knowledge store.'

    $requiredR9AndGhMediaLines = @($content -split '\r?\n' | Where-Object {
        $_ -match '^Source:\s*"\{#(CompanionGh2Dir|GhMediaDir)\}\\' -and $_ -notmatch '\.pdb"'
    })
    Assert-True -Condition ($requiredR9AndGhMediaLines.Count -ge 10) -Message 'Expected required Rook.Gh2 and Rook.GhMedia installer Source lines.'
    foreach ($line in $requiredR9AndGhMediaLines) {
        Assert-NotContains -Text $line -Unexpected 'skipifsourcedoesntexist' -Message "Required Rook.Gh2 / Rook.GhMedia row must not use skipifsourcedoesntexist: $line"
    }
}

function Test-LegacyRuiInstallerMigrationIsExact {
    $content = Get-Content -Path $InstallerScript -Raw
    $codeContent = Get-Content -Path $InstallerCode -Raw
    $installDelete = [regex]::Match($content, '(?ms)^\[InstallDelete\]\s*(.*?)(?=^\[|\z)').Groups[1].Value
    $files = [regex]::Match($content, '(?ms)^\[Files\]\s*(.*?)(?=^\[|\z)').Groups[1].Value

    Assert-NotContains -Text $files -Unexpected 'Rook.rui' -Message 'Installer files must not package Rook.rui.'
    Assert-NotContains -Text $installDelete -Unexpected '8.0\Plug-ins\RookNative' -Message 'Step 5B [InstallDelete] must not touch live Rhino 8 plugin paths.'
    Assert-Contains -Text $codeContent -Expected "if (HostRegVersion = '8.0') or (HostRegVersion = '9.0') then" -Message 'Rhino 8 and Rhino 9 registration commit must delete obsolete RuiFile.'
    Assert-Contains -Text $codeContent -Expected "RegDeleteValue(HKCU, CompBase, 'RuiFile');" -Message 'Rhino 8 registration commit must exact-delete only the obsolete RuiFile registry value.'
    Assert-Contains -Text $codeContent -Expected "RegValueExists(HKCU, BaseKey, 'RuiFile')" -Message 'Installer verification must require RuiFile absence.'
    Assert-NotContains -Text $codeContent -Unexpected 'RuiFile: String;' -Message 'Installer verification must not retain a RuiFile variable.'

    $building = Get-Content -Path $BuildingDoc -Raw
    Assert-NotContains -Text $building -Unexpected 'Copy-Item "src\Rook\bin\Release\net8.0\Rook.rui"' -Message 'Build guidance must not copy net8.0 RUI.'
    Assert-NotContains -Text $building -Unexpected 'Copy-Item "src\Rook\bin\Release\net7.0\Rook.rui"' -Message 'Build guidance must not copy net7.0 RUI.'
    Assert-NotContains -Text $building -Unexpected 'Copy-Item "src\Rook\bin\Release\net48\Rook.rui"' -Message 'Build guidance must not copy net48 RUI.'
    foreach ($destination in @('net8Dest', 'net7Dest', 'net48Dest')) {
        Assert-Contains -Text $building -Expected "Remove-Item -LiteralPath (Join-Path `$$destination `"Rook.rui`") -Force -ErrorAction SilentlyContinue" -Message "Build guidance must exact-delete RUI from $destination."
    }

    $agentReference = Get-Content -Path $IssSourcePaths -Raw
    $claudeReference = Get-Content -Path $ClaudeIssSourcePaths -Raw
    Assert-NotContains -Text $agentReference -Unexpected 'Rook.rui' -Message 'Agent source-path checklist must not require Rook.rui.'
    Assert-NotContains -Text $claudeReference -Unexpected 'Rook.rui' -Message 'Claude source-path checklist must not require Rook.rui.'
    Assert-True -Condition ((Get-FileHash -LiteralPath $IssSourcePaths -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $ClaudeIssSourcePaths -Algorithm SHA256).Hash) -Message 'Mirrored source-path references must remain byte-identical.'
}

function Assert-RuntimeConfigDeclaresTfm {
    param(
        [string]$RuntimeConfigPath,
        [string]$ExpectedTfm
    )

    Assert-True -Condition (Test-Path $RuntimeConfigPath) -Message "Built companion runtimeconfig is missing: $RuntimeConfigPath"

    try {
        $runtimeConfig = Get-Content -Path $RuntimeConfigPath -Raw | ConvertFrom-Json
    } catch {
        throw "Built companion runtimeconfig is malformed JSON: $RuntimeConfigPath"
    }

    $tfm = $runtimeConfig.runtimeOptions.tfm
    Assert-True -Condition ($tfm -eq $ExpectedTfm) -Message "Built companion runtimeconfig must declare runtimeOptions.tfm == $ExpectedTfm; actual value: $tfm"
}

function Test-BuiltCompanionPayloadsExist {
    param([string]$Root = $RepoRoot)
    $net8Rhp = Join-Path $Root 'src\Rook\bin\Release\net8.0\Rook.rhp'
    $net8RookCad = Join-Path $Root 'src\Rook\bin\Release\net8.0\RookCad.dll'
    $net8RookBim = Join-Path $Root 'src\Rook\bin\Release\net8.0\RookBim.dll'
    $net7Rhp = Join-Path $Root 'src\Rook\bin\Release\net7.0\Rook.rhp'
    $net48Rhp = Join-Path $Root 'src\Rook\bin\Release\net48\Rook.rhp'
    $net48RookBim = Join-Path $Root 'src\Rook\bin\Release\net48\RookBim.dll'
    $net48WebView2Core = Join-Path $Root 'src\Rook\bin\Release\net48\Microsoft.Web.WebView2.Core.dll'
    $net48WebView2Loader = Join-Path $Root 'src\Rook\bin\Release\net48\runtimes\win-x64\native\WebView2Loader.dll'
    $gh2Dir = Join-Path $Root 'src\Rook.Gh2\bin\Release\net8.0-windows'
    $ghMediaDir = Join-Path $Root 'src\Rook.GhMedia\bin\Release\net8.0-windows'
    $gh2Manifest = Join-Path $Root 'knowledge\gh2\manifest.json'
    $net8RuntimeConfig = Join-Path $Root 'src\Rook\bin\Release\net8.0\Rook.runtimeconfig.json'
    $net7RuntimeConfig = Join-Path $Root 'src\Rook\bin\Release\net7.0\Rook.runtimeconfig.json'

    Assert-True -Condition (Test-Path $net8Rhp) -Message "Built net8.0 companion payload is missing: $net8Rhp"
    Assert-True -Condition (Test-Path $net8RookCad) -Message "Built RookCAD net8.0 module is missing: $net8RookCad"
    Assert-True -Condition (Test-Path $net8RookBim) -Message "Built RookBIM net8.0 module is missing: $net8RookBim"
    Assert-True -Condition (Test-Path $net7Rhp) -Message "Built net7.0 fallback companion payload is missing: $net7Rhp"
    Assert-True -Condition (Test-Path $net48Rhp) -Message "Built net48 companion payload is missing: $net48Rhp"
    Assert-True -Condition (Test-Path $net48RookBim) -Message "Built RookBIM net48 module is missing: $net48RookBim"
    Assert-True -Condition (Test-Path $net48WebView2Core) -Message "Built net48 WebView2 wrapper is missing: $net48WebView2Core"
    Assert-True -Condition (Test-Path $net48WebView2Loader) -Message "Built net48 WebView2 loader is missing: $net48WebView2Loader"
    foreach ($gh2File in @(
        'Rook.Gh2.dll',
        'Rook.Gh2.deps.json',
        'Rook.Gh2.Reader.dll',
        'Rook.Gh2.Support.dll',
        'Rook.Gh2.GraphRoots.dll',
        'gh2-contracts\examined-types-table.json',
        'gh2-contracts\limits.json',
        'gh2-contracts\refusal-codes.json'
    )) {
        $p = Join-Path $gh2Dir $gh2File
        Assert-True -Condition (Test-Path -LiteralPath $p -PathType Leaf) -Message "Built GH2 payload is missing: $p"
    }
    foreach ($ghMediaFile in @('Rook.GhMedia.gha', 'Rook.GhMedia.deps.json')) {
        $p = Join-Path $ghMediaDir $ghMediaFile
        Assert-True -Condition (Test-Path -LiteralPath $p -PathType Leaf) -Message "Built GhMedia payload is missing: $p"
    }
    Assert-True -Condition (Test-Path -LiteralPath $gh2Manifest -PathType Leaf) -Message "GH2 knowledge manifest is missing: $gh2Manifest"
    Assert-RuntimeConfigDeclaresTfm -RuntimeConfigPath $net8RuntimeConfig -ExpectedTfm 'net8.0'
    Assert-RuntimeConfigDeclaresTfm -RuntimeConfigPath $net7RuntimeConfig -ExpectedTfm 'net7.0'
}

function Test-InstallerPackagesBundledFfmpegPayload {
    $content = Get-Content -Path $InstallerScript -Raw

    Assert-Contains -Text $content -Expected '#define FfmpegDir   RepoRoot + "\third_party\ffmpeg"' -Message 'Installer must define the bundled FFmpeg payload directory.'
    foreach ($fileName in @(
        'ffmpeg.exe',
        'ffmpeg-provenance.json',
        'LICENSE.FFmpeg.txt',
        'LICENSE.zlib.txt',
        'NOTICE.FFmpeg.txt',
        'SOURCE.FFmpeg.txt',
        'README.md'
    )) {
        Assert-FfmpegInstallerLine -FileName $fileName
    }
}

function Test-InstallerPackagesPerHostNoticesAndCustody {
    $iss = Get-Content -LiteralPath $InstallerScript -Raw
    $code = Get-Content -LiteralPath $InstallerCode -Raw
    Assert-Contains -Text $iss -Expected 'DisableDirPage=yes' -Message 'Step 5B installer must lock DefaultDirName with DisableDirPage=yes.'

    $noticeEntries = @(
        @{ Source = '{#RepoRoot}\third_party\occt\LICENSE_LGPL_21.txt'; SubDir = 'notices\occt' },
        @{ Source = '{#RepoRoot}\third_party\occt\OCCT_LGPL_EXCEPTION.txt'; SubDir = 'notices\occt' },
        @{ Source = '{#RepoRoot}\third_party\occt\NOTICE.OCCT.txt'; SubDir = 'notices\occt' },
        @{ Source = '{#RepoRoot}\third_party\occt\SOURCE.OCCT.txt'; SubDir = 'notices\occt' },
        @{ Source = '{#RepoRoot}\src\RookNative\vendor\httplib\LICENSE'; SubDir = 'notices\cpp-httplib' },
        @{ Source = '{#RepoRoot}\src\RookNative\vendor\nlohmann\LICENSE.MIT'; SubDir = 'notices\nlohmann-json' },
        @{ Source = '{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-Archivo.txt'; SubDir = 'notices\fonts' },
        @{ Source = '{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-CormorantGaramond.txt'; SubDir = 'notices\fonts' },
        @{ Source = '{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-EBGaramond.txt'; SubDir = 'notices\fonts' },
        @{ Source = '{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\OFL-JetBrainsMono.txt'; SubDir = 'notices\fonts' },
        @{ Source = '{#RepoRoot}\src\Rook\UI\Vision\Resources\fonts\SOURCES.md'; SubDir = 'notices\fonts' }
    )

    foreach ($notice in $noticeEntries) {
        $lines = @($iss -split '\r?\n' | Where-Object { $_ -like "Source: `"$($notice.Source)`";*" })
        Assert-True -Condition ($lines.Count -eq 2) -Message "Installer must stage notice $($notice.Source) for both Rhino 8 and Rhino 9; found $($lines.Count)."
        foreach ($line in $lines) {
            Assert-Contains -Text $line -Expected 'Flags: ignoreversion uninsneveruninstall' -Message "Notice row must use ignoreversion uninsneveruninstall: $line"
            Assert-NotContains -Text $line -Unexpected 'skipifsourcedoesntexist' -Message "Notice row must fail closed without skipifsourcedoesntexist: $line"
        }
        $r8Expected = "*DestDir: `"{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative\$($notice.SubDir)`"*Components: plugins\rhino8*"
        $r9Expected = "*DestDir: `"{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}\$($notice.SubDir)`"*Components: plugins\rhino9*"
        Assert-True -Condition ((@($lines | Where-Object { $_ -like $r8Expected })).Count -eq 1) -Message "Notice $($notice.Source) missing Rhino 8 staging row."
        Assert-True -Condition ((@($lines | Where-Object { $_ -like $r9Expected })).Count -eq 1) -Message "Notice $($notice.Source) missing Rhino 9 staging row."
    }

    Assert-Contains -Text $code -Expected 'RollbackTransaction' -Message 'Installer must implement atomic rollback transaction.'
    Assert-Contains -Text $code -Expected 'install-ownership.json' -Message 'Installer must persist install-ownership.json custody.'
}

function Test-InstallerPackagesBundledPythonRuntime {
    $content = Get-Content -Path $InstallerScript -Raw

    Assert-Contains -Text $content -Expected 'AppId={{D4F7B8E2-9C1A-4E6B-8D3F-2A5C7E9B1D4F}' -Message 'Step 5B installer must use v2 AppId to avoid appending legacy 1.8.0 unins000.dat.'
    Assert-Contains -Text $content -Expected '#ifndef PythonRuntimeDir' -Message 'Installer must allow PythonRuntimeDir override for compile tests.'
    Assert-Contains -Text $content -Expected '#define PythonRuntimeDir RepoRoot + "\installer\runtime\python\cpython-3.11.9"' -Message 'Installer must define staged private Python runtime directory.'
    Assert-Contains -Text $content -Expected '#define PythonWheelhouseDir RepoRoot + "\installer\runtime\python-wheelhouse"' -Message 'Installer must define staged wheelhouse directory.'
    Assert-Contains -Text $content -Expected '#define PrimeKernelWheelhouseDir RepoRoot + "\installer\runtime\prime\staging\v0.10.8-kernel-wheelhouse"' -Message 'Installer must define staged Prime kernel wheelhouse directory.'
    Assert-Contains -Text $content -Expected 'Source: "{#PythonRuntimeDir}\*"; DestDir: "{localappdata}\Rook\python\cpython-3.11.9"' -Message 'Installer must package private Python runtime.'
    Assert-Contains -Text $content -Expected 'Source: "{#PythonWheelhouseDir}\*"; DestDir: "{app}\python-wheelhouse"' -Message 'Installer must package offline wheelhouse.'
    Assert-Contains -Text $content -Expected 'Source: "{#PrimeKernelWheelhouseDir}\*"; DestDir: "{app}\kernel-wheelhouse"' -Message 'Installer must package offline Prime kernel wheelhouse.'
    Assert-Contains -Text $content -Expected 'requirements-bootstrap-lock.txt' -Message 'Installer must package bootstrap lockfile.'
    Assert-Contains -Text $content -Expected 'requirements-installer-tools-lock.txt' -Message 'Installer must package installer tools lockfile.'
    # Only already-compressed payloads are stored; raw executables stay lzma2-compressed (#595).
    $sourceLines = @($content -split "`r?`n" | Where-Object { $_ -match '^\s*Source:' })
    $stored = @($sourceLines | Where-Object { $_ -match '\bnocompression\b' })
    $nonWheelhouseStored = @($stored | Where-Object { $_ -notmatch '\{#PythonWheelhouseDir\}|\{#PrimeKernelWheelhouseDir\}' })
    Assert-True ($stored.Count -eq 2 -and $nonWheelhouseStored.Count -eq 0) 'Only the wheelhouses may be marked nocompression.'
    foreach ($compressed in @('{#PrimeRuntimePayload}', '{#FfmpegDir}\ffmpeg.exe', '{#PythonRuntimeDir}')) {
        $line = @($sourceLines | Where-Object { $_.Contains($compressed) })
        Assert-True ($line.Count -ge 1 -and -not ($line -match '\bnocompression\b')) "$compressed must stay compressed (lzma2 saves ~73%)."
    }
    Assert-Contains -Text $content -Expected 'Source: "{#InstallerToolsLockfile}"; DestDir: "{app}"; Components: mcp chirp' -Message 'Installer tools lockfile must ship with every Python runtime component.'
    Assert-Contains -Text $content -Expected 'Name: "{localappdata}\Rook\installer-cache"' -Message 'Uninstall must remove the finalizer installer cache.'
    Assert-Contains -Text $content -Expected 'requirements-rook-lock.txt' -Message 'Installer must package Rook lockfile.'
    Assert-Contains -Text $content -Expected 'requirements-chirp-lock.txt' -Message 'Installer must package Chirp lockfile.'
    Assert-Contains -Text $content -Expected 'requirements-prime-kernel-lock.txt' -Message 'Installer must package Prime kernel lockfile.'
    Assert-Contains -Text $content -Expected 'python-runtime-manifest.json' -Message 'Installer must package Python runtime manifest.'
    Assert-Contains -Text $content -Expected 'rook_dpapi.py' -Message 'Installer must ship current-user data protection.'
    Assert-Contains -Text $content -Expected 'rook_client_config.py' -Message 'Setup and doctor must use the same client configuration helper.'
    Assert-Contains -Text $content -Expected 'python_runtime_install.py' -Message 'Installer must package runtime install helper.'
}

function Test-PublicInstallerDoesNotRequireUserPython {
    $content = (Get-Content -Path $InstallerScript -Raw) + "`n" + (Get-Content -Path $InstallerCode -Raw)

    Assert-NotContains -Text $content -Unexpected 'Python MCP Server (requires Python 3.10+)' -Message 'Public MCP component must not require user Python.'
    Assert-NotContains -Text $content -Unexpected 'Chirp — LLM-powered Grasshopper components (requires MCP + Python 3.10+)' -Message 'Public Chirp component must not require user Python.'
    Assert-NotContains -Text $content -Unexpected 'Python 3.10+ is required for the MCP server and Chirp but was not found.' -Message 'Installer must not block public MCP/Chirp install on user Python.'
    Assert-NotContains -Text $content -Unexpected 'Filename: "{code:GetPythonPath}"' -Message 'Post-install must not be launched through user Python discovery.'
    Assert-Contains -Text $content -Expected 'ExpandConstant(''{localappdata}\Rook\python\cpython-3.11.9\python.exe'')' -Message 'Post-install must run on bundled private Python.'
}

function Test-InstallerDoesNotCollectApiKey {
    $content = (Get-Content -Path $InstallerScript -Raw) + "`n" + (Get-Content -Path $InstallerCode -Raw)

    Assert-NotContains -Text $content -Unexpected 'ApiKeyPage' -Message 'Installer must not define an API key wizard page.'
    Assert-NotContains -Text $content -Unexpected 'CreateInputQueryPage' -Message 'Installer must not prompt for any text input.'
    Assert-NotContains -Text $content -Unexpected 'WriteEnvFile' -Message 'Installer must not write a keyed MCP .env file.'
    Assert-NotContains -Text $content -Unexpected 'WriteChirpEnvFileIfMissing' -Message 'Installer must not write a keyed Chirp .env file.'
    Assert-NotContains -Text $content -Unexpected 'ANTHROPIC_API_KEY=' -Message 'Installer must not write an Anthropic API key anywhere.'
    Assert-NotContains -Text $content -Unexpected "'\.env'" -Message 'Installer must not create .env files; users configure keys after install.'

    $postInstallSource = Get-Content -Path $PostInstallScript -Raw
    Assert-Contains -Text $postInstallSource -Expected 'CHIRP_INFERENCE_TIMEOUT_SECONDS=300' -Message 'New Chirp .env.example files must expose the timeout default.'
    Assert-Contains -Text $postInstallSource -Expected 'if not chirp_example.exists()' -Message 'Existing Chirp .env.example files must remain untouched.'
    Assert-NotContains -Text $postInstallSource -Unexpected 'If you entered your API key during install' -Message '.env.example templates must not reference a removed installer prompt.'
}

function Test-InstallerFailsWhenPostInstallFails {
    $content = (Get-Content -Path $InstallerScript -Raw) + "`n" + (Get-Content -Path $InstallerCode -Raw)
    $runSectionMatch = [regex]::Match($content, '(?ms)^\[Run\]\s*(?<body>.*?)(?=^\[|$)')
    $runSection = if ($runSectionMatch.Success) { $runSectionMatch.Groups['body'].Value } else { '' }

    Assert-NotContains -Text $content -Unexpected 'Filename: "{localappdata}\Rook\python\cpython-3.11.9\python.exe"; Parameters: """{app}\post_install.py""' -Message 'Post-install must not run through [Run], which cannot gate child exit codes.'
    Assert-True -Condition (-not [regex]::IsMatch($runSection, '(?i)(post_install\.py|cpython-3\.11\.9\\python\.exe)')) -Message 'Post-install must not run through [Run], which cannot gate child exit codes.'
    Assert-Contains -Text $content -Expected 'function RunPostInstallSetup(): Boolean;' -Message 'Installer must run post_install.py from Pascal script where ResultCode can be checked.'
    Assert-Contains -Text $content -Expected 'Exec(PythonExe, Args, '''', SW_HIDE, ewWaitUntilTerminated, ResultCode)' -Message 'Installer post-install runner must capture the child process exit code.'
    Assert-Contains -Text $content -Expected 'ResultCode <> 0' -Message 'Installer must explicitly reject a nonzero post_install.py exit code.'
    Assert-Contains -Text $content -Expected 'Abort;' -Message 'Installer must abort when post_install.py fails instead of reporting success.'
    Assert-Contains -Text $content -Expected 'function GetCustomSetupExitCode(): Integer;' -Message 'Installer must return non-zero exit code on silent post-install rollback.'
    Assert-Contains -Text $content -Expected 'function ShouldSkipPage(PageID: Integer): Boolean;' -Message 'Installer must skip wpFinished when post-install rolls back.'
    Assert-NotContains -Text $content -Unexpected 'Rook Python setup failed' -Message 'Installer must not misdiagnose client/finalization failures as Python setup failures.'
    Assert-Contains -Text $content -Expected 'Rook post-install finalization failed' -Message 'Installer failure dialog must name post-install finalization, not only Python setup.'
}

function Test-InstallerExplainsOfflineWheelhouseProgress {
    $content = (Get-Content -Path $InstallerScript -Raw) + "`n" + (Get-Content -Path $InstallerCode -Raw)

    Assert-Contains -Text $content -Expected 'installing bundled wheels offline (no internet download required)' -Message 'Installer progress must explain the long Python finalization is offline wheelhouse work, not dependency download.'
    Assert-Contains -Text $content -Expected 'WizardForm.StatusLabel.Update' -Message 'Installer must repaint the progress label before long post-install work starts.'
    Assert-Contains -Text $content -Expected 'FinalizingRookPage: TOutputMarqueeProgressWizardPage;' -Message 'Installer must define an indeterminate finalization progress page.'
    Assert-True -Condition ([regex]::IsMatch($content, '(?s)CreateOutputMarqueeProgressPage\(\s*''Finalizing Rook''')) -Message 'Installer must create a dedicated Finalizing Rook marquee page.'
    Assert-Contains -Text $content -Expected 'First-time setup can take 10-12 minutes. The installer is still working.' -Message 'Finalization page must tell users the long wait is expected and active.'
    Assert-Contains -Text $content -Expected 'private Python, bundled wheels, MCP entries, skills, and validation' -Message 'Finalization page must name the real work being performed.'
    Assert-Contains -Text $content -Expected 'FinalizingRookPage.Show;' -Message 'Installer must show the finalization page before post-install work starts.'
    Assert-Contains -Text $content -Expected 'FinalizingRookPage.Animate;' -Message 'Installer must animate the indeterminate finalization page.'
    Assert-Contains -Text $content -Expected 'HideFinalizingRookPage();' -Message 'Installer must hide the finalization page after post-install work returns.'
    Assert-True -Condition ([regex]::IsMatch($content, '(?s)ShowFinalizingRookPage\(\);.*?try.*?Exec\(PythonExe, Args, '''', SW_HIDE, ewWaitUntilTerminated, ResultCode\).*?finally\s+HideFinalizingRookPage\(\);')) -Message 'Installer must protect finalization page cleanup with try/finally around the blocking post-install Exec.'
    Assert-NotContains -Text $content -Unexpected 'FinalizingRookPage.SetProgress' -Message 'Finalization UX must remain indeterminate and must not fake percentages.'
    Assert-Contains -Text $content -Expected 'Post-install setup script (always included, launched from Pascal script)' -Message 'Installer source comment must not claim post_install.py is launched from [Run].'
    Assert-NotContains -Text $content -Unexpected 'Post-install setup script (always included, used by [Run])' -Message 'Installer source comment must not contradict the Pascal-script post-install contract.'
}

function Test-UninstallUsesRecordedPrivatePython {
    $content = (Get-Content -Path $InstallerScript -Raw) + "`n" + (Get-Content -Path $InstallerCode -Raw)

    Assert-Contains -Text $content -Expected 'python_path.txt' -Message 'Installer must record private Python path for uninstall cleanup.'
    Assert-Contains -Text $content -Expected '{localappdata}\Rook\python\cpython-3.11.9\python.exe' -Message 'Uninstall must have a deterministic private Python fallback path.'
    Assert-Contains -Text $content -Expected 'CurUninstallStepChanged' -Message 'Installer must run uninstall cleanup from the uninstall hook.'
    Assert-Contains -Text $content -Expected '--uninstall' -Message 'Uninstall cleanup must invoke post_install.py --uninstall.'
    Assert-Contains -Text $content -Expected 'install-ownership.json' -Message 'Uninstall custody must be driven by install-ownership.json.'
    Assert-NotContains -Text $content -Unexpected 'PythonExe := GetPythonPath()' -Message 'Uninstall must not depend on user Python discovery.'
}

function Test-ChatServiceUserPythonFallbackIsDevOnly {
    $chatManager = Join-Path $RepoRoot 'src\Rook\UI\Chat\ChatServiceManager.cs'
    $content = Get-Content -Path $chatManager -Raw

    Assert-Contains -Text $content -Expected 'ROOK_ALLOW_USER_PYTHON_DISCOVERY' -Message 'Chat service PATH Python discovery must be gated by explicit support override.'
    Assert-Contains -Text $content -Expected 'AllowUserPythonDiscovery' -Message 'Chat manager must centralize user Python fallback policy.'
    Assert-Contains -Text $content -Expected 'DiscoverManagedVenvPython()' -Message 'Chat manager must prefer managed Rook venv.'
    Assert-Contains -Text $content -Expected 'IsReleaseManifestContract' -Message 'Chat manager must reject stale/source-shaped release manifests.'
    Assert-Contains -Text $content -Expected 'AllowProjectRootEnvironment' -Message 'ROOK_PROJECT_ROOT propagation must be gated behind explicit dev/support mode.'
    Assert-Contains -Text $content -Expected 'release manifest workingDirectory' -Message 'Release chat manifest validation must enforce the installed mcp_server working directory.'
    Assert-Contains -Text $content -Expected 'release manifest module' -Message 'Release chat manifest validation must enforce the chat service module.'
    Assert-Contains -Text $content -Expected 'Path.Combine(localAppData, "Rook", "app")' -Message 'Release chat manifest validation must compare ROOK_INSTALL_ROOT to the exact installed app path.'
    Assert-Contains -Text $content -Expected 'Path.Combine(localAppData, "Rook", "data")' -Message 'Release chat manifest validation must compare ROOK_DATA_DIR to the exact installed data path.'
    Assert-Contains -Text $content -Expected 'ROOK_DSPY_RESTRICT_PICKLE' -Message 'Release chat manifest validation must require DSPy restricted pickle.'
    Assert-Contains -Text $content -Expected 'DSPY_CACHEDIR' -Message 'Release chat manifest validation must require the installed DSPy cache directory.'
    Assert-Contains -Text $content -Expected 'Path.Combine(expectedDataDir, "dspy-cache")' -Message 'Release chat manifest validation must compare DSPY_CACHEDIR to the exact installed data cache path.'
    Assert-Contains -Text $content -Expected 'Path.Combine(expectedInstallRoot, "chirp")' -Message 'Release chat manifest validation must compare CHIRP_HOME to the exact installed Chirp home.'
    Assert-Contains -Text $content -Expected 'BuildReleaseManifestEnvironment' -Message 'Auto-generated release chat manifests must include the full release environment contract.'
    Assert-Contains -Text $content -Expected 'IsReleaseManifestContract(manifest, out var generatedReleaseReason)' -Message 'Auto-generated release-shaped manifests must be validated before use.'
    Assert-NotContains -Text $content -Unexpected 'DiscoverManagedVenvPython() ?? DiscoverPython()' -Message 'Chat manager must not unconditionally fall back to PATH Python.'
    Assert-NotContains -Text $content -Unexpected '"ANTHROPIC_API_KEY", "OPENAI_API_KEY", "ROOK_PROJECT_ROOT", "ROOK_LOG_LEVEL"' -Message 'Release chat child process must not unconditionally inherit ROOK_PROJECT_ROOT.'
}

function Test-FfmpegValidatorRequiresReleaseSourceBundleArgument {
    Assert-True -Condition (Test-Path $FfmpegValidationScript) -Message "FFmpeg validation script is missing: $FfmpegValidationScript"

    $script = Get-Content -Path $FfmpegValidationScript -Raw
    Assert-Contains -Text $script -Expected 'SourceBundleManifestPath' -Message 'FFmpeg validator must require a release source-bundle manifest path.'
    Assert-Contains -Text $script -Expected 'Assert-SourceBundleManifest' -Message 'FFmpeg validator must verify the staged release source bundle.'
}

function Test-FfmpegBuildScriptUsesAgentlessSignatureVerification {
    Assert-True -Condition (Test-Path $FfmpegBuildScript) -Message "FFmpeg build script is missing: $FfmpegBuildScript"

    $script = Get-Content -Path $FfmpegBuildScript -Raw
    Assert-Contains -Text $script -Expected 'gpg --batch --import-options show-only --import --with-colons' -Message 'FFmpeg build script must inspect the signing key fingerprint without importing it into a user keyring.'
    Assert-Contains -Text $script -Expected 'gpgv --keyring' -Message 'FFmpeg build script must verify the source signature through gpgv and an explicit trusted keyring.'
    Assert-NotContains -Text $script -Unexpected '--homedir' -Message 'FFmpeg build script must not depend on a private GPG homedir or gpg-agent startup.'
}

function Test-FfmpegBuildRecipeTargetsOnlyFfmpegProgram {
    Assert-True -Condition (Test-Path $FfmpegBuildScript) -Message "FFmpeg build script is missing: $FfmpegBuildScript"
    Assert-True -Condition (Test-Path $FfmpegConfigureRecipe) -Message "FFmpeg configure recipe is missing: $FfmpegConfigureRecipe"

    $script = Get-Content -Path $FfmpegBuildScript -Raw
    $configureRecipe = Get-Content -Path $FfmpegConfigureRecipe -Raw
    Assert-Contains -Text $configureRecipe -Expected '--disable-programs' -Message 'FFmpeg configure recipe must disable default programs before re-enabling ffmpeg.'
    Assert-Contains -Text $configureRecipe -Expected '--enable-ffmpeg' -Message 'FFmpeg configure recipe must explicitly re-enable the ffmpeg executable.'
    Assert-True -Condition ($script -match '(?m)^make -j\S+ ffmpeg\.exe\r?$') -Message 'FFmpeg build script must build the ffmpeg.exe target specifically.'
}

function Test-InstallerRequiresNativePluginBuildOutput {
    $nativeLine = (Get-Content -Path $InstallerScript | Where-Object { $_ -like 'Source: "{#NativePlugin}"*' }) -join "`n"

    Assert-Contains -Text $nativeLine -Expected 'Source: "{#NativePlugin}"' -Message 'Installer must include the native plugin source line.'
    Assert-NotContains -Text $nativeLine -Unexpected 'skipifsourcedoesntexist' -Message 'Release installer must fail packaging when RookNative.rhp is missing.'
}

function Test-InstallerPackagesNativeVcRuntimeAppLocal {
    $content = Get-Content -Path $InstallerScript -Raw
    $releaseDocs = @(
        Get-Content -Path $IssSourcePaths -Raw
        Get-Content -Path $ClaudeIssSourcePaths -Raw
    ) -join "`n"

    Assert-Contains -Text $content -Expected '#define VcRedistRoot "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Redist\MSVC\14.44.35112\x64"' -Message 'Installer must pin the VS 14.44 x64 redistributable source used by the native build.'
    Assert-Contains -Text $content -Expected '#define VcRedistCrtDir VcRedistRoot + "\Microsoft.VC143.CRT"' -Message 'Installer must define the VC143 CRT redist source directory.'
    Assert-Contains -Text $content -Expected '#define VcRedistMfcDir VcRedistRoot + "\Microsoft.VC143.MFC"' -Message 'Installer must define the VC143 MFC redist source directory.'
    Assert-Contains -Text $releaseDocs -Expected 'Native VC Runtime Payload (build-machine prerequisite)' -Message 'Release source checklist must document the native VC runtime payload.'
    Assert-Contains -Text $releaseDocs -Expected '$VcRedistRoot = "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Redist\MSVC\14.44.35112\x64"' -Message 'Release source verification script must check the VS 14.44 redist root.'

    foreach ($dll in @(
        'concrt140.dll',
        'msvcp140.dll',
        'vcruntime140.dll',
        'vcruntime140_1.dll'
    )) {
        Assert-Contains -Text $releaseDocs -Expected "Microsoft.VC143.CRT\$dll" -Message "Release source checklist must include VC CRT runtime DLL: $dll."
        $lines = @(Get-Content -Path $InstallerScript | Where-Object { $_ -like "Source: `"{#VcRedistCrtDir}\$dll`";*" })
        Assert-True -Condition ($lines.Count -eq 2) -Message "Installer must stage VC CRT runtime DLL $dll for both Rhino 8 and Rhino 9."
        foreach ($line in $lines) {
            Assert-Contains -Text $line -Expected "Source: `"{#VcRedistCrtDir}\$dll`"" -Message "Installer must package VC CRT runtime DLL app-local: $dll."
            Assert-Contains -Text $line -Expected 'Flags: ignoreversion uninsneveruninstall' -Message "VC CRT runtime DLL must use ignoreversion uninsneveruninstall: $dll."
            Assert-NotContains -Text $line -Unexpected 'skipifsourcedoesntexist' -Message "Release installer must fail packaging when VC CRT runtime DLL is missing: $dll."
        }
        Assert-True -Condition ((@($lines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"*Components: plugins\rhino8*' })).Count -eq 1) -Message "Installer must stage VC CRT DLL $dll for Rhino 8."
        Assert-True -Condition ((@($lines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"*Components: plugins\rhino9*' })).Count -eq 1) -Message "Installer must stage VC CRT DLL $dll for Rhino 9."
    }

    foreach ($dll in @(
        'mfc140.dll',
        'mfc140u.dll'
    )) {
        Assert-Contains -Text $releaseDocs -Expected "Microsoft.VC143.MFC\$dll" -Message "Release source checklist must include VC MFC runtime DLL: $dll."
        $lines = @(Get-Content -Path $InstallerScript | Where-Object { $_ -like "Source: `"{#VcRedistMfcDir}\$dll`";*" })
        Assert-True -Condition ($lines.Count -eq 2) -Message "Installer must stage VC MFC runtime DLL $dll for both Rhino 8 and Rhino 9."
        foreach ($line in $lines) {
            Assert-Contains -Text $line -Expected "Source: `"{#VcRedistMfcDir}\$dll`"" -Message "Installer must package VC MFC runtime DLL app-local: $dll."
            Assert-Contains -Text $line -Expected 'Flags: ignoreversion uninsneveruninstall' -Message "VC MFC runtime DLL must use ignoreversion uninsneveruninstall: $dll."
            Assert-NotContains -Text $line -Unexpected 'skipifsourcedoesntexist' -Message "Release installer must fail packaging when VC MFC runtime DLL is missing: $dll."
        }
        Assert-True -Condition ((@($lines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"*Components: plugins\rhino8*' })).Count -eq 1) -Message "Installer must stage VC MFC DLL $dll for Rhino 8."
        Assert-True -Condition ((@($lines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"*Components: plugins\rhino9*' })).Count -eq 1) -Message "Installer must stage VC MFC DLL $dll for Rhino 9."
    }
}

function Test-InstallerPackagesOcctRuntimeAppLocal {
    $content = Get-Content -Path $InstallerScript -Raw
    $releaseDocs = @(
        Get-Content -Path $IssSourcePaths -Raw
        Get-Content -Path $ClaudeIssSourcePaths -Raw
    ) -join "`n"

    Assert-Contains -Text $content -Expected '#ifndef OcctRuntimeRoot' -Message 'Installer must allow the OCCT runtime root to be overridden at compile time.'
    Assert-Contains -Text $content -Expected '#define OcctRuntimeRoot RepoRoot + "\..\OCCT\build-rook\win64\vc14\bin"' -Message 'Installer must pin the OCCT 8 runtime bin source used by the native build.'
    Assert-Contains -Text $releaseDocs -Expected 'Native OCCT Runtime Payload (build-machine prerequisite)' -Message 'Release source checklist must document the native OCCT runtime payload.'
    # One resolved OCCT runtime root (#598): Step 3B's validator, this check and ISCC share it.
    Assert-Contains -Text $releaseDocs -Expected "if (-not `$OcctRuntimeRoot) { throw 'Resolve `$OcctRuntimeRoot in Step 3B first.' }" -Message 'Release source verification script must reuse the OCCT runtime root resolved in Step 3B.'
    Assert-True (-not $releaseDocs.Contains('$OcctRuntimeRoot = "$Repo\..\OCCT\build-rook\win64\vc14\bin"')) 'Release source verification script must not re-derive the OCCT runtime root.'

    foreach ($dll in @(
        'TKernel.dll',
        'TKMath.dll',
        'TKG2d.dll',
        'TKG3d.dll',
        'TKGeomBase.dll',
        'TKGeomAlgo.dll',
        'TKBRep.dll',
        'TKTopAlgo.dll',
        'TKPrim.dll',
        'TKBO.dll',
        'TKShHealing.dll'
    )) {
        Assert-Contains -Text $releaseDocs -Expected $dll -Message "Release source checklist must include OCCT runtime DLL: $dll."
        $lines = @(Get-Content -Path $InstallerScript | Where-Object { $_ -like "Source: `"{#OcctRuntimeRoot}\$dll`";*" })
        Assert-True -Condition ($lines.Count -eq 2) -Message "Installer must stage OCCT runtime DLL $dll for both Rhino 8 and Rhino 9."
        foreach ($line in $lines) {
            Assert-Contains -Text $line -Expected "Source: `"{#OcctRuntimeRoot}\$dll`"" -Message "Installer must package OCCT runtime DLL app-local: $dll."
            Assert-Contains -Text $line -Expected 'Flags: ignoreversion uninsneveruninstall' -Message "OCCT runtime DLL must use ignoreversion uninsneveruninstall: $dll."
            Assert-NotContains -Text $line -Unexpected 'skipifsourcedoesntexist' -Message "Release installer must fail packaging when OCCT runtime DLL is missing: $dll."
        }
        Assert-True -Condition ((@($lines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative"*Components: plugins\rhino8*' })).Count -eq 1) -Message "Installer must stage OCCT runtime DLL $dll for Rhino 8."
        Assert-True -Condition ((@($lines | Where-Object { $_ -like '*DestDir: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}"*Components: plugins\rhino9*' })).Count -eq 1) -Message "Installer must stage OCCT runtime DLL $dll for Rhino 9."
    }
}

function Test-InstallerRegistersRhinoPluginFileNamesUnderPluginSubkey {
    $issActive = ((Get-Content -Path $InstallerScript -Raw) -split '\r?\n' | Where-Object { $_ -notmatch '^\s*;' }) -join "`n"
    $codeContent = Get-Content -Path $InstallerCode -Raw

    Assert-NotContains -Text $issActive -Unexpected '[Registry]' -Message 'Step 5B installer must not define static [Registry] plugin rows; HKCU writes occur atomically in ssPostInstall.'
    Assert-Contains -Text $codeContent -Expected "ROOK_NATIVE_GUID = 'A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906'" -Message 'Installer must define native plugin GUID.'
    Assert-Contains -Text $codeContent -Expected "ROOK_COMPANION_GUID = 'B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B'" -Message 'Installer must define companion plugin GUID.'
    Assert-Contains -Text $codeContent -Expected "RegWriteStringValue(HKCU, NativeBase + '\PlugIn', 'FileName', NativePath)" -Message 'Native plugin FileName must be written under the Rhino PlugIn subkey.'
    Assert-Contains -Text $codeContent -Expected "RegWriteStringValue(HKCU, CompBase + '\PlugIn', 'FileName', CompanionPath)" -Message 'Companion FileName must be written under the Rhino PlugIn subkey.'
}

function Test-InstallerWritesRhinoPluginEnumerationMetadata {
    $content = Get-Content -Path $InstallerCode -Raw

    foreach ($prefix in @('NativeBase', 'CompBase')) {
        Assert-Contains -Text $content -Expected "RegWriteStringValue(HKCU, $prefix, 'EnglishName'" -Message "Installer must pre-populate EnglishName for $prefix."
        Assert-Contains -Text $content -Expected "RegWriteStringValue(HKCU, $prefix, 'Organization', 'Bringfire')" -Message "Installer must pre-populate Organization for $prefix."
        Assert-Contains -Text $content -Expected "RegWriteStringValue(HKCU, $prefix, 'Description'" -Message "Installer must pre-populate Description for $prefix."
        Assert-Contains -Text $content -Expected "RegWriteStringValue(HKCU, $prefix, 'RegPath'" -Message "Installer must pre-populate RegPath for $prefix."
        Assert-Contains -Text $content -Expected "RegWriteDWordValue(HKCU, $prefix, 'AddToHelpMenu', 0)" -Message "Installer must pre-populate AddToHelpMenu for $prefix."
        Assert-Contains -Text $content -Expected "RegWriteDWordValue(HKCU, $prefix, 'DirectoryInstall', 0)" -Message "Installer must pre-populate DirectoryInstall for $prefix."
    }
    Assert-Contains -Text $content -Expected "RegWriteDWordValue(HKCU, CompBase, 'LoadProtection', 1)" -Message 'Installer must set Companion LoadProtection=1.'
    Assert-Contains -Text $content -Expected "RegWriteStringValue(HKCU, NativeBase + '\CommandList', 'AIGumball', '2;AIGumball')" -Message 'Installer must pre-populate native AIGumball command entry.'
    foreach ($command in @(
        'RestartRookChatService',
        'ShowRookChat',
        'ShowRookKnowledgeGraph',
        'ShowRookVision',
        'UVBoxMapping'
    )) {
        Assert-Contains -Text $content -Expected "RegWriteStringValue(HKCU, CompBase + '\CommandList', '$command', '2;$command')" -Message "Installer must pre-populate companion command list entry $command."
    }

    Assert-Contains -Text $content -Expected 'RequiredStringValues: TArrayOfString;' -Message 'Installer post-install verification must check required plugin metadata, not only sparse load fields.'
    Assert-Contains -Text $content -Expected 'RequiredCommandValues: TArrayOfString;' -Message 'Installer post-install verification must check required command-list entries.'
}

function Test-InstallerBlocksWhenRhinoOrRevitAreRunning {
    $content = Get-Content -Path $InstallerCode -Raw

    Assert-Contains -Text $content -Expected 'function IsProcessRunning(const ImageName: String): Boolean;' -Message 'Installer must define a process-running check.'
    Assert-Contains -Text $content -Expected 'function IsRhinoHostRunning(): Boolean;' -Message 'Installer must define a Rhino/Revit host-running check.'
    Assert-Contains -Text $content -Expected "IsProcessRunning('Rhino.exe')" -Message 'Installer must block when Rhino.exe is running.'
    Assert-Contains -Text $content -Expected "IsProcessRunning('Rhinoceros.exe')" -Message 'Installer must block when Rhinoceros.exe is running.'
    Assert-Contains -Text $content -Expected "IsProcessRunning('Revit.exe')" -Message 'Installer must block when Revit.exe is running.'
    Assert-Contains -Text $content -Expected 'Close Rhino, Rhino.Inside.Revit, and Revit before installing Rook.' -Message 'Installer must tell users to close Rhino/Revit before install.'
    Assert-Contains -Text $content -Expected 'Result := False;' -Message 'Installer must abort setup when host applications are running.'
}

function Test-InstallerWarnsRegistrationIsPerWindowsUser {
    $installerContent = Get-Content -Path $InstallerCode -Raw
    $readmeContent = Get-Content -Path (Join-Path $RepoRoot 'installer\pre-install-readme.txt') -Raw

    Assert-Contains -Text $installerContent -Expected 'Rook installs Rhino plug-ins for the current Windows user only.' -Message 'Installer must warn that Rhino registration is per-user.'
    Assert-Contains -Text $installerContent -Expected 'If an administrator installs Rook for someone else, Rhino will not see the plug-ins in that user profile.' -Message 'Installer must warn against admin-for-another-user installs.'
    Assert-Contains -Text $readmeContent -Expected 'Run this installer as the same Windows user who runs Rhino/Revit.' -Message 'Pre-install readme must warn about per-user Rhino registration.'
}

function Test-InstallerVerifiesRhinoPluginRegistrationAfterInstall {
    $content = Get-Content -Path $InstallerCode -Raw

    Assert-Contains -Text $content -Expected 'function VerifyPluginRegistration(const HostRegVersion, Guid, FileName: String; IsDotNet: Cardinal; LoadMode: Cardinal): Boolean;' -Message 'Installer must define parameterized registry verification for Rhino plugins.'
    Assert-Contains -Text $content -Expected 'function VerifyRhinoPluginInstall(): Boolean;' -Message 'Installer must run post-install Rhino plugin verification.'
    Assert-Contains -Text $content -Expected "VerifyPluginRegistration('8.0', ROOK_NATIVE_GUID, R8Dir + '\RookNative.rhp', 0, 1)" -Message 'Installer must verify native Rhino 8 registry registration.'
    Assert-Contains -Text $content -Expected "VerifyPluginRegistration('8.0', ROOK_COMPANION_GUID, R8Dir + '\net8.0\Rook.rhp', 1, 2)" -Message 'Installer must verify companion Rhino 8 net8.0 registry registration.'
    Assert-Contains -Text $content -Expected "VerifyPluginRegistration('9.0', ROOK_NATIVE_GUID, R9Dir + '\RookNative.rhp', 0, 1)" -Message 'Installer must verify native Rhino 9 registry registration.'
    Assert-Contains -Text $content -Expected "VerifyPluginRegistration('9.0', ROOK_COMPANION_GUID, R9Dir + '\net8.0\Rook.rhp', 1, 2)" -Message 'Installer must verify companion Rhino 9 net8.0 registry registration.'
    Assert-Contains -Text $content -Expected "WriteHostPluginRegistry('8.0', R8Live + '\RookNative.rhp', R8Live + '\net8.0\Rook.rhp')" -Message 'Installer must register the net8.0 companion runtime child RHP anchor.'
    Assert-NotContains -Text $content -Unexpected "WriteHostPluginRegistry('8.0', R8Live + '\RookNative.rhp', R8Live + '\net7.0\Rook.rhp')" -Message 'Installer must not register the net7.0 companion runtime child as the standalone Rhino anchor.'
    Assert-Contains -Text $content -Expected 'Rook copied the plug-in files, but Rhino registration verification failed.' -Message 'Installer must surface a clear post-install registration failure.'
    Assert-Contains -Text $content -Expected 'Restart Rhino after installation.' -Message 'Installer must remind users to restart Rhino after installer-time registry writes.'
}

function Test-UninstallRemovesGeneratedRuntimeArtifacts {
    $installerContent = Get-Content -Path $InstallerScript -Raw
    $postInstallContent = Get-Content -Path $PostInstallScript -Raw
    Assert-True -Condition ($installerContent -match '(?im)^UninstallLogMode=overwrite\s*$') -Message 'Upgrades must retire the legacy recursive Temp\rook uninstall instruction.'
    $uninstallDeleteMatch = [regex]::Match($installerContent, '(?ms)^\[UninstallDelete\]\s*(?<block>.*?)(?=^\[)')
    Assert-True -Condition $uninstallDeleteMatch.Success -Message 'Installer must define an [UninstallDelete] block.'
    $uninstallDeleteBlock = $uninstallDeleteMatch.Groups['block'].Value
    $uninstallCleanupMatch = [regex]::Match($postInstallContent, '(?ms)^def uninstall_cleanup\(\) -> None:.*?^def main\(\) -> int:')
    Assert-True -Condition $uninstallCleanupMatch.Success -Message 'post_install.py must define uninstall_cleanup before main.'
    $uninstallCleanup = $uninstallCleanupMatch.Value

    foreach ($path in @(
        '{app}\prime',
        '{localappdata}\Rook\python',
        '{localappdata}\Rook\venv',
        '{localappdata}\Rook\logs',
        '{localappdata}\Rook\discovery'
    )) {
        Assert-Contains -Text $uninstallDeleteBlock -Expected "Type: filesandordirs; Name: `"$path`"" -Message "Uninstall must remove generated disposable Rook path: $path"
    }

    foreach ($path in @(
        '{app}',
        '{app}\mcp_server',
        '{app}\chirp',
        '{localappdata}\Rook\app',
        '{localappdata}\Rook',
        '{localappdata}\Rook\data',
        '{localappdata}\Rook\rookvision_director',
        '{localappdata}\Rook\gh2',
        '{localappdata}\Rook\registry',
        '{localappdata}\Temp\rook',
        '{userappdata}\Rook',
        '{userappdata}\Rook\artifacts'
    )) {
        Assert-NotContains -Text $uninstallDeleteBlock -Unexpected "Type: filesandordirs; Name: `"$path`"" -Message "Default uninstall must preserve durable user data: $path"
    }

    Assert-Contains -Text $uninstallDeleteBlock -Expected 'Preserve user data and RookVision artifact stores.' -Message 'Uninstall block must document durable artifact preservation.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected '(runtime_root / "app",' -Message 'The app directory may contain user .env files.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected '(temp_root,' -Message 'The temp Rook directory also holds fallback user state.'
    Assert-Contains -Text $uninstallCleanup -Expected 'temp_root / "chat_service.log"' -Message 'Remove only named temporary diagnostics.'
    Assert-Contains -Text $uninstallCleanup -Expected 'runtime_root / "python"' -Message 'Uninstall cleanup must remove the private Python runtime installed by the public installer.'
    Assert-Contains -Text $uninstallCleanup -Expected 'runtime_root / "venv"' -Message 'Uninstall cleanup must remove the managed Python venv created by post_install.py.'
    Assert-Contains -Text $uninstallCleanup -Expected 'runtime_root / "discovery"' -Message 'Uninstall cleanup must remove shared Rook discovery metadata for a fresh reinstall surface.'
    Assert-Contains -Text $uninstallCleanup -Expected 'preserving user data and artifacts' -Message 'Python uninstall cleanup must document durable artifact preservation.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected 'runtime_root / "data"' -Message 'Default uninstall must preserve local durable Rook data.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected 'runtime_root / "rookvision_director"' -Message 'Default uninstall must preserve RookVisionDirector output artifacts.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected '_remove_tree(runtime_root' -Message 'Default uninstall must not remove the parent runtime root because it contains durable data and RookVision artifacts.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected 'shutil.rmtree(runtime_root' -Message 'Default uninstall must not recursively delete the parent runtime root.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected 'roaming_root' -Message 'Default uninstall must preserve user-level Rook roaming state, including artifacts and sessions.'
    Assert-NotContains -Text $uninstallCleanup -Unexpected 'Path(os.environ.get("APPDATA", "")) / "Rook"' -Message 'Default uninstall must not compute the durable roaming Rook root for deletion.'
}

function Test-PostInstallValidationUsesMultiRuntimeCompanionLayout {
    $postInstall = Get-Content -Path $PostInstallScript -Raw
    $doctor = Get-Content -Path $DoctorScript -Raw
    $combined = @($postInstall, $doctor) -join "`n"

    Assert-Contains -Text $combined -Expected 'MANAGED_COMPANION_RUNTIMES = ("net8.0", "net7.0", "net48")' -Message 'Post-install validation must know the managed companion runtime folders.'
    Assert-Contains -Text $combined -Expected 'plugin_dir / runtime / "Rook.rhp"' -Message 'Post-install validation must check runtime-child companion RHP payloads.'
    Assert-Contains -Text $combined -Expected 'Rook.rhp {runtime} deployed' -Message 'Post-install validation must label runtime-child companion checks.'
    Assert-Contains -Text $postInstall -Expected '"--skip-handshake"' -Message 'Post-install validation must not fail installation on MCP handshake performance thresholds.'
    Assert-NotContains -Text $combined -Unexpected 'plugin_dir / "Rook.rhp"' -Message 'Post-install validation must not require a root-level Rook.rhp companion payload.'
}

function Test-ReleaseWorkflowDocsUseMultiRuntimeCompanionOutputs {
    $skill = Get-Content -Path $BuildReleaseSkill -Raw
    $claudeSkill = Get-Content -Path $ClaudeBuildReleaseSkill -Raw
    $issDocs = Get-Content -Path $IssSourcePaths -Raw
    $claudeIssDocs = Get-Content -Path $ClaudeIssSourcePaths -Raw
    $combined = @(
        $skill
        $issDocs
        $claudeSkill
        $claudeIssDocs
        (Get-Content -Path $BuildingDoc -Raw)
        (Get-Content -Path $VersionLocations -Raw)
    ) -join "`n"

    foreach ($docSpec in @(
        @{ Name = 'Agents build-release SKILL.md'; Text = $skill },
        @{ Name = 'Claude build-release SKILL.md'; Text = $claudeSkill }
    )) {
        $step5Match = [regex]::Match($docSpec.Text, '(?ms)^## Step 5:.*?(?=^## Step 6:)')
        Assert-True -Condition $step5Match.Success -Message "$($docSpec.Name) must define ## Step 5 before ## Step 6."
        $step5CodeMatch = [regex]::Match($step5Match.Value, '(?ms)```powershell\s*(?<code>.*?)```')
        Assert-True -Condition $step5CodeMatch.Success -Message "$($docSpec.Name) ## Step 5 must contain an executable powershell build block."
        $step5Code = $step5CodeMatch.Groups['code'].Value
        foreach ($proj in @(
            'src\Rook\Rook.csproj',
            'src\RookCad\RookCad.csproj',
            'src\RookBim\RookBim.csproj',
            'src\Rook.Gh2\Rook.Gh2.csproj',
            'src\Rook.GhMedia\Rook.GhMedia.csproj',
            'src\Rook.Vision.Qualification\Rook.Vision.Qualification.csproj'
        )) {
            Assert-Contains -Text $step5Code -Expected $proj -Message "$($docSpec.Name) Step 5 build loop must include $proj."
        }
        Assert-Contains -Text $step5Code -Expected 'dotnet build $proj -c Release --no-incremental -p:RhinoPluginDir=__skip__' -Message "$($docSpec.Name) Step 5 build loop must run dotnet build with --no-incremental -p:RhinoPluginDir=__skip__."
        Assert-Contains -Text $step5Code -Expected 'if ($LASTEXITCODE -ne 0)' -Message "$($docSpec.Name) Step 5 build loop must check LASTEXITCODE."
    }
    Assert-Contains -Text $combined -Expected 'dotnet build src\Rook\Rook.csproj -c Release' -Message 'Release workflow docs must build all companion target frameworks.'
    Assert-Contains -Text $combined -Expected 'dotnet build src\RookBim\RookBim.csproj -c Release' -Message 'Release workflow docs must build the RookBIM module after the managed companion.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net8.0\Rook.rhp' -Message 'Release workflow docs must reference the net8.0 companion output.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net8.0\Rook.runtimeconfig.json' -Message 'Release workflow docs must mention the net8.0 runtimeconfig output.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net8.0\RookCad.dll' -Message 'Release workflow docs must require the RookCAD module in the net8.0 companion payload.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net7.0\Rook.rhp' -Message 'Release workflow docs must reference the net7.0 companion output.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net7.0\Rook.runtimeconfig.json' -Message 'Release workflow docs must mention the net7.0 runtimeconfig output.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net48\Rook.rhp' -Message 'Release workflow docs must reference the net48 companion output.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net48\RookBim.dll' -Message 'Release workflow docs must require the RookBIM module in the net48 companion payload.'
    Assert-Contains -Text $combined -Expected 'src\Rook\bin\Release\net48\runtimes' -Message 'Release workflow docs must copy net48 runtime assets for WebView2 panels.'
    Assert-Contains -Text $skill -Expected 'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.dll' -Message 'Build-release SKILL.md must verify built Rook.Gh2.dll.'
    Assert-Contains -Text $skill -Expected 'src\Rook.GhMedia\bin\Release\net8.0-windows\Rook.GhMedia.gha' -Message 'Build-release SKILL.md must verify built Rook.GhMedia.gha.'
    Assert-Contains -Text $issDocs -Expected 'knowledge\gh2\manifest.json' -Message 'iss-source-paths.md must verify knowledge\gh2\manifest.json.'
    Assert-Contains -Text $issDocs -Expected 'third_party\ffmpeg\LICENSE.zlib.txt' -Message 'iss-source-paths.md must verify FFmpeg LICENSE.zlib.txt.'
    Assert-Contains -Text $combined -Expected 'Rhino.Inside.Revit' -Message 'Release workflow docs must require Rhino.Inside.Revit smoke coverage for release validation.'
    Assert-Contains -Text $combined -Expected 'direct-registry' -Message 'Release workflow docs must call out the direct-registry loader assumption.'
    Assert-Contains -Text $combined -Expected 'companion self-report' -Message 'Release workflow docs must require managed companion self-report evidence.'
    Assert-Contains -Text $combined -Expected 'companion_self_report' -Message 'Release workflow docs must include companion_self_report in smoke manifests.'
    Assert-Contains -Text $combined -Expected 'statusUpdatedUtc' -Message 'Release workflow docs must require the managed companion self-report freshness timestamp.'
    Assert-Contains -Text $combined -Expected 'smoke_started_utc' -Message 'Release workflow docs must include the release smoke start timestamp.'
    Assert-Contains -Text $combined -Expected 'Do not cite Yak/package-manager layout docs as proof' -Message 'Release workflow docs must not treat Yak package layout docs as proof for the Inno installer.'
}

function Test-BuildReleaseDocsRequireBundledPythonPayload {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
        Get-Content -Path $IssSourcePaths -Raw
        Get-Content -Path $ClaudeIssSourcePaths -Raw
    ) -join "`n"

    Assert-Contains -Text $combined -Expected 'scripts\python-runtime\stage-rook-python-runtime.ps1' -Message 'Release docs must stage private Python runtime.'
    Assert-Contains -Text $combined -Expected 'scripts\python-runtime\build-rook-python-wheelhouse.ps1' -Message 'Release docs must build offline Python wheelhouse.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\python\cpython-3.11.9\python.exe' -Message 'Source checklist must require staged private Python runtime.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\python-wheelhouse' -Message 'Source checklist must require staged wheelhouse.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\requirements-bootstrap-lock.txt' -Message 'Source checklist must require bootstrap lockfile.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\requirements-installer-tools-lock.txt' -Message 'Source checklist must require installer tools lockfile.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\requirements-rook-lock.txt' -Message 'Source checklist must require Rook lockfile.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\requirements-chirp-lock.txt' -Message 'Source checklist must require Chirp lockfile.'
    Assert-Contains -Text $combined -Expected 'installer\runtime\python-runtime-manifest.json' -Message 'Source checklist must require Python runtime manifest.'
    Assert-Contains -Text $combined -Expected 'rook.local_testing_proof python-smoke-evidence' -Message 'Release docs must collect Python smoke evidence mechanically from the installed runtime.'
}

function Test-BuildReleaseWorkflowUsesWindowsPowerShellCommands {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $IssSourcePaths -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
        Get-Content -Path $ClaudeIssSourcePaths -Raw
        Get-Content -Path $VersionLocations -Raw
        Get-Content -Path $ClaudeVersionLocations -Raw
        Get-Content -Path $BuildingDoc -Raw
    ) -join "`n"

    $forbidden = @(
        'grep -',
        'ls -la',
        'cat > /tmp',
        '/tmp/rook_build.bat',
        'rm -f',
        'wc -l'
    )

    foreach ($pattern in $forbidden) {
        Assert-NotContains -Text $combined -Unexpected $pattern -Message "Release workflow docs still contain bash-only command text: $pattern"
    }

    Assert-Contains -Text $combined -Expected 'Test-Path' -Message 'Release workflow docs must use PowerShell path checks.'
    Assert-Contains -Text $combined -Expected 'Select-String' -Message 'Release workflow docs must use PowerShell text checks.'
    Assert-Contains -Text $combined -Expected '$env:TEMP' -Message 'Release workflow docs must create temporary build scripts using Windows temp paths.'
}

function Test-BuildReleaseReferencesStaySynchronized {
    $agentVersionLocations = (Get-Content -Path $VersionLocations -Raw) -replace "`r`n", "`n"
    $claudeVersionLocations = (Get-Content -Path $ClaudeVersionLocations -Raw) -replace "`r`n", "`n"

    Assert-True -Condition ($agentVersionLocations -eq $claudeVersionLocations) -Message 'Codex and Claude build-release version-location references must stay synchronized.'
}

function Test-BuildReleaseVersionBumpIncludesRookBim {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
        Get-Content -Path $VersionLocations -Raw
        Get-Content -Path $ClaudeVersionLocations -Raw
    ) -join "`n"

    Assert-Contains -Text $combined -Expected 'Release branch version bump (10 files / 14 edits)' -Message 'Release workflow must own the complete version bump surface.'
    Assert-NotContains -Text $combined -Unexpected 'Release branch version bump (7 files / 10 edits)' -Message 'Release workflow must not retain the stale seven-file version bump count.'
    Assert-Contains -Text $combined -Expected '14 edits across these 10 files' -Message 'Version-location docs must declare the complete release surface.'
    Assert-Contains -Text $combined -Expected 'src/RookBim/RookBim.csproj' -Message 'Version-location docs must list the RookBIM project version.'
    Assert-Contains -Text $combined -Expected 'src\RookBim\RookBim.csproj, `' -Message 'Step 1 version verification must scan RookBIM.'
    Assert-Contains -Text $combined -Expected 'Expect 12 string matches' -Message 'Step 1 version verification must count all dotted version values.'
    Assert-Contains -Text $combined -Expected 'mcp_server/uv.lock' -Message 'Version-location docs must include local-project lock metadata.'
    Assert-Contains -Text $combined -Expected '.claude-plugin/plugin.json' -Message 'Version-location docs must include the Claude plugin manifest.'
    Assert-Contains -Text $combined -Expected 'metadata.version' -Message 'Version-location docs must name the marketplace metadata version.'
    Assert-Contains -Text $combined -Expected 'plugins[0].version' -Message 'Version-location docs must name the marketplace plugin version.'
    Assert-Contains -Text $combined -Expected 'git add mcp_server\pyproject.toml mcp_server\uv.lock installer\RookSetup.iss src\Rook\Rook.csproj src\RookBim\RookBim.csproj' -Message 'Release commit command must stage the full managed and lock version surface.'
}

function Test-BuildReleaseWorkflowUsesReleaseBranchAndExactArtifacts {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
    ) -join "`n"

    Assert-NotContains -Text $combined -Unexpected 'git push origin main' -Message 'Release workflow must not document direct pushes to main.'
    Assert-Contains -Text $combined -Expected 'git switch -c release/vX.Y.Z' -Message 'Release workflow must make the release branch explicit.'
    Assert-Contains -Text $combined -Expected 'validate-release-artifacts.ps1' -Message 'Release workflow must run executable release artifact validation.'
    Assert-Contains -Text $combined -Expected '-RequireInstallerNewerThanScript' -Message 'Release workflow must opt into same-worktree stale installer detection.'
    Assert-Contains -Text $combined -Expected 'release-manifest-X.Y.Z.json' -Message 'Release workflow must produce a release manifest with exact artifact identity.'
    Assert-Contains -Text $combined -Expected 'git_sha' -Message 'Release manifest requirements must include the exact git SHA being released.'
    Assert-Contains -Text $combined -Expected 'installer_sha256' -Message 'Release manifest requirements must include the installer SHA-256.'
    Assert-Contains -Text $combined -Expected 'ffmpeg_source_bundle_sha256' -Message 'Release manifest requirements must include the FFmpeg source bundle SHA-256.'
}

function Test-BuildReleaseDocsRequirePerHostSmokeManifest {
    $skill = Get-Content -Path $BuildReleaseSkill -Raw
    $claudeSkill = Get-Content -Path $ClaudeBuildReleaseSkill -Raw
    $validator = Get-Content -Path $ReleaseArtifactValidator -Raw

    foreach ($doc in @($skill, $claudeSkill, $validator)) {
        foreach ($token in @(
            'rhino8_standalone',
            'rhino9_standalone',
            'rhino_inside_revit',
            'expected_host_major',
            'host_runtime',
            'plugin_manager_listed',
            'chat_service_manifest_path',
            'chat_service_health',
            'companion_self_report',
            'assemblyLocation',
            'startupComplete',
            'statusUpdatedUtc',
            'ghmedia_loaded',
            'ghmedia_component',
            'gh2_bridge_ready',
            'gh2_document',
            'gh2_snapshot',
            'rookbim_loaded',
            'rookbim_assembly'
        )) {
            Assert-Contains -Text $doc -Expected $token -Message "Smoke contract document must require $token."
        }
    }
    Assert-Contains -Text $validator -Expected 'release smoke manifest hosts.rhino8_standalone' -Message 'Release artifact validator must validate Rhino 8 standalone smoke evidence separately.'
    Assert-Contains -Text $validator -Expected 'release smoke manifest hosts.rhino9_standalone' -Message 'Release artifact validator must validate Rhino 9 standalone smoke evidence separately.'
    Assert-Contains -Text $validator -Expected 'release smoke manifest hosts.rhino_inside_revit' -Message 'Release artifact validator must validate Rhino.Inside.Revit smoke evidence separately.'
}

function Test-BuildReleaseWorkflowPublishesFfmpegSourceBundle {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
    ) -join "`n"

    Assert-Contains -Text $combined -Expected 'rook-ffmpeg-8.1.1-source-bundle.zip' -Message 'GitHub release command must attach the FFmpeg source bundle zip.'
    Assert-Contains -Text $combined -Expected 'rook-ffmpeg-source-bundle-manifest.json' -Message 'GitHub release command must attach the FFmpeg source bundle manifest.'
    Assert-Contains -Text $combined -Expected 'Rook-Setup-X.Y.Z.exe' -Message 'GitHub release command must attach the installer.'
}

function Test-NativeReleaseBuildSelectsVcvarsToolset {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
        Get-Content -Path $BuildNativeScript -Raw
    ) -join "`n"

    Assert-Contains -Text $combined -Expected '-vcvars_ver=14.44' -Message 'Release native build docs/scripts must initialize vcvars with the known-good 14.44 toolset family.'
    Assert-Contains -Text $combined -Expected '$vcvarsVersion' -Message 'Native build script must derive and pass a vcvars toolset selector.'
}

function Test-ReleaseArtifactValidatorExists {
    Assert-True -Condition (Test-Path $ReleaseArtifactValidator) -Message "Release artifact validator is missing: $ReleaseArtifactValidator"
    $content = Get-Content -Path $ReleaseArtifactValidator -Raw

    Assert-Contains -Text $content -Expected 'installer_sha256' -Message 'Release artifact validator must emit installer SHA-256.'
    Assert-Contains -Text $content -Expected 'ffmpeg_source_bundle_sha256' -Message 'Release artifact validator must emit FFmpeg source bundle SHA-256.'
    Assert-Contains -Text $content -Expected 'git_sha' -Message 'Release artifact validator must bind artifacts to a git SHA.'
    Assert-Contains -Text $content -Expected 'System.Reflection.AssemblyName' -Message 'Release artifact validator must inspect managed assembly versions.'
    Assert-Contains -Text $content -Expected 'VersionInfo' -Message 'Release artifact validator must inspect native file version metadata.'
    Assert-Contains -Text $content -Expected 'src\Rook\bin\Release\net8.0\RookCad.dll' -Message 'Release artifact validator must require the built RookCAD net8.0 module.'
    Assert-Contains -Text $content -Expected 'src\Rook\bin\Release\net48\RookBim.dll' -Message 'Release artifact validator must require the built RookBIM net48 module.'
    Assert-Contains -Text $content -Expected 'src\Rook\bin\Release\net8.0\RookBim.dll' -Message 'Release artifact validator must require the built RookBIM net8.0 module.'
    Assert-Contains -Text $content -Expected 'Rook.Gh2.dll' -Message 'Release artifact validator must require Rook.Gh2.dll.'
    Assert-Contains -Text $content -Expected 'Rook.GhMedia.gha' -Message 'Release artifact validator must require Rook.GhMedia.gha.'
    Assert-Contains -Text $content -Expected 'knowledge\gh2' -Message 'Release artifact validator must verify GH2 knowledge manifest.'
    Assert-Contains -Text $content -Expected 'RookSetupCode.inc' -Message 'Release artifact validator must check RookSetupCode.inc freshness under -RequireInstallerNewerThanScript.'
    Assert-Contains -Text $content -Expected 'rook_bim' -Message 'Release artifact validator must record RookBIM module identity in the release manifest.'
    Assert-Contains -Text $content -Expected 'rook_bim_net8' -Message 'Release artifact validator must record RookBIM net8.0 module identity in the release manifest.'
    Assert-Contains -Text $content -Expected 'rook_gh2' -Message 'Release artifact validator must record Rook.Gh2 identity in the release manifest.'
    Assert-Contains -Text $content -Expected 'rook_ghmedia' -Message 'Release artifact validator must record Rook.GhMedia identity in the release manifest.'
    Assert-Contains -Text $content -Expected 'gh2_knowledge' -Message 'Release artifact validator must record GH2 knowledge identity in the release manifest.'
}

function Test-NativePdbRequirementIsConsistent {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $IssSourcePaths -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
        Get-Content -Path $ClaudeIssSourcePaths -Raw
    ) -join "`n"
    $agentIss = Get-Content -Path $IssSourcePaths -Raw
    $claudeIss = Get-Content -Path $ClaudeIssSourcePaths -Raw

    Assert-Contains -Text $combined -Expected 'RookNative.pdb` | Optional' -Message 'Release source checklist must describe the native PDB as optional to match installer skipifsourcedoesntexist behavior.'
    Assert-Contains -Text $combined -Expected '$optionalFiles' -Message 'Release source verification script must put optional artifacts in an optional file list.'
    Assert-Contains -Text $combined -Expected 'OPTIONAL MISSING' -Message 'Release source verification script must report absent optional artifacts without failing the checklist.'
    Assert-NotContains -Text $agentIss -Unexpected '$files = @(
  "src\RookNative\bin\Release\x64\RookNative.rhp",
  "src\RookNative\bin\Release\x64\RookNative.pdb",' -Message 'Codex release source verification script must not require RookNative.pdb.'
    Assert-NotContains -Text $claudeIss -Unexpected '$files = @(
  "src\RookNative\bin\Release\x64\RookNative.rhp",
  "src\RookNative\bin\Release\x64\RookNative.pdb",' -Message 'Claude release source verification script must not require RookNative.pdb.'
}

function Test-BuildReleaseDocsRequireFfmpegValidation {
    $combined = @(
        Get-Content -Path $BuildReleaseSkill -Raw
        Get-Content -Path $IssSourcePaths -Raw
        Get-Content -Path $ClaudeBuildReleaseSkill -Raw
        Get-Content -Path $ClaudeIssSourcePaths -Raw
        Get-Content -Path $BuildingDoc -Raw
    ) -join "`n"

    Assert-Contains -Text $combined -Expected 'scripts\validate-ffmpeg-bundle.ps1' -Message 'Release docs must require the FFmpeg bundle validation guard.'
    Assert-Contains -Text $combined -Expected 'scripts\ffmpeg\build-rook-ffmpeg.ps1' -Message 'Release docs must require the Rook-owned FFmpeg build script.'
    Assert-Contains -Text $combined -Expected 'scripts\ffmpeg\rook-ffmpeg-enable-allowlist.json' -Message 'Release docs must reference the FFmpeg configure allowlist.'
    Assert-Contains -Text $combined -Expected 'scripts\ffmpeg\rook-ffmpeg-source.json' -Message 'Release docs must reference the pinned FFmpeg source metadata.'
    Assert-Contains -Text $combined -Expected 'SourceBundleManifestPath' -Message 'Release docs must pass the staged source-bundle manifest to FFmpeg validation.'
    Assert-Contains -Text $combined -Expected 'third_party\ffmpeg\README.md' -Message 'Release docs must include the installed FFmpeg README in path checks.'
}

function Test-LegacyGitHubReleaseWorkflowIsDisabled {
    Assert-True -Condition (Test-Path $ReleaseWorkflow) -Message "Release workflow file is missing: $ReleaseWorkflow"
    $content = Get-Content -Path $ReleaseWorkflow -Raw

    Assert-Contains -Text $content -Expected 'Legacy Build and Release Disabled' -Message 'Legacy GitHub release workflow must be explicitly disabled.'
    Assert-Contains -Text $content -Expected 'scripts\validate-ffmpeg-bundle.ps1' -Message 'Disabled workflow must point release owners at the FFmpeg-validating release path.'
    Assert-Contains -Text $content -Expected 'throw "This ZIP-based release workflow is retired.' -Message 'Legacy GitHub release workflow must fail before producing artifacts.'
    Assert-NotContains -Text $content -Unexpected 'softprops/action-gh-release' -Message 'Legacy GitHub release workflow must not create releases.'
    Assert-NotContains -Text $content -Unexpected 'actions/upload-artifact' -Message 'Legacy GitHub release workflow must not upload bypass artifacts.'
    Assert-NotContains -Text $content -Unexpected 'Compress-Archive' -Message 'Legacy GitHub release workflow must not package the old ZIP release.'
}

function Test-InstallerUsesRookProcessPreflight {
    $content = (Get-Content -Path $InstallerScript -Raw) + "`n" + (Get-Content -Path $InstallerCode -Raw)

    Assert-Contains -Text $content -Expected 'CloseApplications=no' -Message 'Installer must disable Inno Restart Manager close-app behavior.'
    Assert-Contains -Text $content -Expected 'RestartApplications=no' -Message 'Installer must not restart raw python -m rook processes after install.'
    Assert-Contains -Text $content -Expected 'SetupLogging=yes' -Message 'Installer must enable Inno setup logging as a backstop.'
    Assert-Contains -Text $content -Expected 'Source: "rook_process_preflight.ps1"; Flags: dontcopy' -Message 'Preflight helper must be embedded for ExtractTemporaryFile before [Files].'
    Assert-Contains -Text $content -Expected 'ExtractTemporaryFile(''rook_process_preflight.ps1'')' -Message 'PrepareToInstall must extract the helper to {tmp}.'
    Assert-Contains -Text $content -Expected 'function RunRookProcessPreflight' -Message 'Installer must run Rook process preflight before [Files].'
    Assert-Contains -Text $content -Expected 'RunRookPreflightHelper(''enumerate''' -Message 'Preflight must run helper enumeration mode.'
    Assert-Contains -Text $content -Expected 'RunRookPreflightHelper(''close''' -Message 'Preflight must run helper close mode after consent or silent implied consent.'
    Assert-Contains -Text $content -Expected 'RunRookPreflightHelper(''record-outcome''' -Message 'Consent cancellation must be recorded by the helper, not Pascal SaveStringToFile.'
    Assert-Contains -Text $content -Expected 'WizardSilent' -Message 'Silent and very-silent installs must imply consent.'
    Assert-Contains -Text $content -Expected 'CurInstallProgressChanged' -Message 'Installer must either re-sweep during [Files] or explicitly document the accepted race in the PR.'
    Assert-Contains -Text $content -Expected 'function GetTickCount: Cardinal; external ''GetTickCount@kernel32.dll stdcall'';' -Message '[Files] re-sweep timer must import GetTickCount from kernel32.dll for Inno Pascal Script compilation.'
    Assert-Contains -Text $content -Expected 'GetTickCount' -Message '[Files] re-sweep must be time-throttled and not spawn PowerShell on every progress tick.'
    Assert-Contains -Text $content -Expected 'RookPreflightResweepEnabled: Boolean;' -Message '[Files] re-sweeps must have an explicit phase gate.'
    Assert-Contains -Text $content -Expected 'if not RookPreflightResweepEnabled then' -Message '[Files] re-sweeps must check the phase gate before launching the helper.'
    Assert-Contains -Text $content -Expected 'RookPreflightResweepEnabled := False;' -Message 'Installer must disable [Files] re-sweeps before post-install finalization starts.'
    Assert-NotContains -Text $content -Unexpected 'RunRookPreflightHelperNoWait' -Message '[Files] re-sweeps must not launch PowerShell asynchronously because it can overlap ssPostInstall.'
    Assert-NotContains -Text $content -Unexpected 'ewNoWait' -Message '[Files] re-sweeps must wait for the helper to exit before Inno can enter ssPostInstall.'
    Assert-Contains -Text $content -Expected 'Rook process preflight re-sweep exit code' -Message '[Files] re-sweeps must log the helper exit code for installer forensics.'
    Assert-Contains -Text $content -Expected 'IntToStr(ResultCode)' -Message '[Files] re-sweeps must include the helper exit code value in the Inno log.'
    Assert-Contains -Text $content -Expected 'Rook process preflight re-sweep failed' -Message '[Files] re-sweeps must log helper failures prominently.'
    $progressMatch = [regex]::Match($content, '(?ms)^procedure CurInstallProgressChanged\(.*?^end;')
    Assert-True -Condition $progressMatch.Success -Message 'Installer must define CurInstallProgressChanged for [Files] re-sweeps.'
    $progressBody = $progressMatch.Value
    $resweepFailurePattern = "(?s)RunRookPreflightHelper\('close', '', ResultCode\).*?if \(\(not ResweepOk\) or \(ResultCode <> 0\)\) then.*?RookPreflightResweepEnabled := False;.*?Rook process preflight re-sweep failed"
    Assert-True -Condition ([regex]::IsMatch($progressBody, $resweepFailurePattern)) -Message '[Files] re-sweeps must log helper failures and disable further re-sweeps.'
    Assert-NotContains -Text $progressBody -Unexpected 'Abort;' -Message '[Files] re-sweeps must not abort from the progress callback after install mutation has started.'
    Assert-NotContains -Text $progressBody -Unexpected 'MsgBox(' -Message '[Files] re-sweeps must not show a second conflict dialog from the progress callback.'
    Assert-Contains -Text $content -Expected 'Rook agent server' -Message 'Consent dialog must name Rook agent servers in plain language.'
}

function Test-InstallerDeletesStaleChildChatManifests {
    $content = Get-Content -Path $InstallerScript -Raw
    $installDeleteMatch = [regex]::Match($content, '(?ms)^\[InstallDelete\]\s*(?<block>.*?)(?=^\[Files\])')
    Assert-True -Condition $installDeleteMatch.Success -Message 'Installer must place [InstallDelete] before [Files] so stale stage directories are cleaned before payload extraction.'
    $installDeleteBlock = $installDeleteMatch.Groups['block'].Value

    $actualInstallDeleteRows = @(
        $installDeleteBlock -split '\r?\n' |
            ForEach-Object { $_.Trim() } |
            Where-Object { $_ -and -not $_.StartsWith(';') } |
            Sort-Object -CaseSensitive
    )
    $expectedInstallDeleteRows = @(
        'Type: filesandordirs; Name: "{app}\.claude-plugin"',
        'Type: filesandordirs; Name: "{app}\.claude"',
        'Type: filesandordirs; Name: "{app}\hooks"',
        'Type: files; Name: "{app}\scripts\session-start.sh"',
        'Type: filesandordirs; Name: "{app}\.agents\skills"; Components: codex antigravity',
        'Type: filesandordirs; Name: "{app}\Skills"',
        'Type: filesandordirs; Name: "{app}\.codex"',
        'Type: files; Name: "{app}\.mcp.json"',
        'Type: files; Name: "{app}\BUILDING.md"',
        'Type: filesandordirs; Name: "{app}\python-wheelhouse"; Components: mcp chirp',
        'Type: filesandordirs; Name: "{app}\kernel-wheelhouse"; Components: mcp',
        'Type: filesandordirs; Name: "{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage"; Components: plugins\rhino8',
        'Type: filesandordirs; Name: "{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage"; Components: plugins\rhino9',
        'Type: filesandordirs; Name: "{userappdata}\Grasshopper\Libraries\.rook-stage"; Components: ghmedia'
    ) | Sort-Object -CaseSensitive
    Assert-True -Condition (($actualInstallDeleteRows -join "`n") -ceq ($expectedInstallDeleteRows -join "`n")) -Message "Installer [InstallDelete] rows drifted from approved set.`nActual:`n$($actualInstallDeleteRows -join "`n")"
}

function Test-InstallerExactRefreshesPythonWheelhouse {
    $content = Get-Content -LiteralPath $InstallerScript -Raw
    $installDeleteMatch = [regex]::Match(
        $content,
        '(?ms)^\[InstallDelete\]\s*(?<block>.*?)(?=^\[Files\])'
    )
    $filesMatch = [regex]::Match(
        $content,
        '(?ms)^\[Files\]\s*(?<block>.*?)(?=^\[|\z)'
    )

    Assert-True -Condition $installDeleteMatch.Success -Message '[InstallDelete] must precede [Files].'
    Assert-True -Condition $filesMatch.Success -Message 'Installer must contain a [Files] section.'

    $deleteLine = 'Type: filesandordirs; Name: "{app}\python-wheelhouse"; Components: mcp chirp'
    $copyLine = 'Source: "{#PythonWheelhouseDir}\*"; DestDir: "{app}\python-wheelhouse"; Components: mcp chirp; Flags: ignoreversion nocompression'
    $deleteLines = @(
        $installDeleteMatch.Groups['block'].Value -split '\r?\n' |
            Where-Object { $_ -match 'python-wheelhouse' } |
            ForEach-Object { $_.Trim() }
    )
    $copyLines = @(
        $filesMatch.Groups['block'].Value -split '\r?\n' |
            Where-Object { $_ -match 'DestDir: "\{app\}\\python-wheelhouse"' } |
            ForEach-Object { $_.Trim() }
    )

    Assert-True -Condition ($deleteLines.Count -eq 1) -Message "Expected exactly one wheelhouse deletion; found $($deleteLines.Count)."
    Assert-True -Condition ($deleteLines[0] -ceq $deleteLine) -Message 'Wheelhouse deletion must use the exact owned directory, filesandordirs, and mcp chirp components.'
    Assert-True -Condition ($copyLines.Count -eq 1) -Message "Expected exactly one wheelhouse replacement copy; found $($copyLines.Count)."
    Assert-True -Condition ($copyLines[0] -ceq $copyLine) -Message 'Wheelhouse replacement must preserve the exact source, destination, components, and flags.'
}

function Test-InstallerExactRefreshesPrimeKernelWheelhouse {
    $content = Get-Content -LiteralPath $InstallerScript -Raw
    $installDeleteMatch = [regex]::Match(
        $content,
        '(?ms)^\[InstallDelete\]\s*(?<block>.*?)(?=^\[Files\])'
    )
    $filesMatch = [regex]::Match(
        $content,
        '(?ms)^\[Files\]\s*(?<block>.*?)(?=^\[|\z)'
    )

    Assert-True -Condition $installDeleteMatch.Success -Message '[InstallDelete] must precede [Files].'
    Assert-True -Condition $filesMatch.Success -Message 'Installer must contain a [Files] section.'

    $deleteLine = 'Type: filesandordirs; Name: "{app}\kernel-wheelhouse"; Components: mcp'
    $copyLine = 'Source: "{#PrimeKernelWheelhouseDir}\*"; DestDir: "{app}\kernel-wheelhouse"; Components: mcp; Flags: ignoreversion nocompression'
    $deleteLines = @(
        $installDeleteMatch.Groups['block'].Value -split '\r?\n' |
            Where-Object { $_ -match 'kernel-wheelhouse' } |
            ForEach-Object { $_.Trim() }
    )
    $copyLines = @(
        $filesMatch.Groups['block'].Value -split '\r?\n' |
            Where-Object { $_ -match 'DestDir: "\{app\}\\kernel-wheelhouse"' } |
            ForEach-Object { $_.Trim() }
    )

    Assert-True -Condition ($deleteLines.Count -eq 1) -Message "Expected exactly one kernel wheelhouse deletion; found $($deleteLines.Count)."
    Assert-True -Condition ($deleteLines[0] -ceq $deleteLine) -Message 'Kernel wheelhouse deletion must use the exact owned directory, filesandordirs, and mcp component.'
    Assert-True -Condition ($copyLines.Count -eq 1) -Message "Expected exactly one kernel wheelhouse replacement copy; found $($copyLines.Count)."
    Assert-True -Condition ($copyLines[0] -ceq $copyLine) -Message 'Kernel wheelhouse replacement must preserve the exact source, destination, components, and flags.'
}

# Says what stops the release steps from refusing an unsuitable Prime payload, or returns nothing.
function Get-PrimeAdmissionProblem {
    param([string]$Gate)
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($Gate, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { return 'the commands do not parse' }
    $verifications = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true) |
        Where-Object { $_.Extent.Text -match 'prime_runtime_artifact verify' })
    if ($verifications.Count -ne 1) { return 'the shared verifier must be invoked exactly once' }
    # The whole command is compared: a changed, repeated or commented-out option would weaken it.
    $expected = '& $verificationPython -I -m rook.agent.chat.prime_runtime_artifact verify --runtime-root $PrimeRuntimePayload --expected-runtime-id $payload.Name --skills-source (Join-Path $repoRoot ''installer/agent-assets/prime-skills'')'
    if ($verifications[0].Extent.Text -cne $expected) {
        return "only sealed-wheel Python may admit the payload, and its skills must be compared with this checkout: $expected"
    }
    $statements = @($ast.EndBlock.Statements)
    $index = [Array]::IndexOf([string[]]@($statements | ForEach-Object { $_.Extent.Text }), $expected)
    if ($index -lt 0) { return 'the verifier must run unconditionally' }
    $refusal = 'if ($LASTEXITCODE -ne 0) { throw ''Prime runtime payload verification refused.'' }'
    if ($index + 1 -ge $statements.Count -or $statements[$index + 1].Extent.Text -cne $refusal) {
        return "a refusal must stop the release immediately after the verifier: $refusal"
    }
    return $null
}

function Test-PrimeIncomingPromotionConsumers {
    $content = Get-Content -LiteralPath $InstallerScript -Raw
    $codeContent = Get-Content -LiteralPath $InstallerCode -Raw
    $active = (($content -split '\r?\n' | Where-Object { $_ -notmatch '^\s*;' }) -join "`n") + "`n" + $codeContent
    Assert-Contains $active '#ifndef PrimeRuntimePayload' 'ISCC must require an explicit assembled Prime payload.'
    $copies = @($active -split '\n' | Where-Object { $_ -match '^Source:.*\{#PrimeRuntimePayload\}' })
    Assert-True ($copies.Count -eq 1) 'Only one complete Prime payload copy is permitted.'
    Assert-Contains $copies[0] 'DestDir: "{code:GetPrimeIncomingDir}"' 'Installer must only stage incoming Prime bytes.'
    Assert-Contains $active "' --prime-incoming-dir `"' + GetPrimeIncomingDir('')" 'Post-install must consume that same cached incoming path.'
    Assert-NotContains $active 'DestDir: "{app}\prime\runtimes' 'Installer must not overlay final runtime directories.'
    Assert-NotContains $active 'DestName: "current.json"' 'Installer must not publish the current pointer.'
    $delete = [regex]::Match($active, '(?ms)^\[InstallDelete\](.*?)(?=^\[)').Groups[1].Value
    Assert-True (-not ($delete -match '(?i)[\\/]prime|[\\/]rookchat[\\/]acp|Name: "\{app\}"')) 'Repair/upgrade deletion must exclude Prime siblings and ACP data.'
    $skill = Get-Content -LiteralPath $BuildReleaseSkill -Raw
    $gate = [regex]::Match($skill, '(?ms)<!-- prime-payload-admission -->\s*```powershell\s*(.*?)```').Groups[1].Value
    Assert-True (-not [string]::IsNullOrWhiteSpace($gate)) 'Release must admit the assembled payload before ISCC.'
    $problem = Get-PrimeAdmissionProblem $gate
    Assert-True ($null -eq $problem) "Release admission: $problem"
    $verifyLine = @($gate -split '\r?\n' | Where-Object { $_ -match 'prime_runtime_artifact verify' })[0]
    $throwLine = "if (`$LASTEXITCODE -ne 0) { throw 'Prime runtime payload verification refused.' }"
    Assert-Contains $gate $throwLine 'The weakened-admission cases below need the exact exit-code check.'
    $sourceOption = " --skills-source (Join-Path `$repoRoot 'installer/agent-assets/prime-skills')"
    foreach ($case in @(
        @('the skills option removed', $gate.Replace($sourceOption, '')),
        @('the skills option commented out', $gate.Replace($sourceOption, " #$sourceOption")),
        @('a second skills option', $gate.Replace($verifyLine, "$verifyLine --skills-source other")),
        @('the exit-code check removed', $gate.Replace($throwLine, '')),
        @('the exit-code check disabled', $gate.Replace($throwLine, "if (`$false) { $throwLine }")),
        @('another command before the exit-code check', $gate.Replace($throwLine, "cmd /c exit 0`n$throwLine")),
        @('the verifier in a branch that never runs', $gate.Replace($verifyLine, "if (`$false) { $verifyLine }")),
        @('the verifier removed', $gate.Replace($verifyLine, ''))
    )) {
        Assert-True ($case[1] -cne $gate) "Weakened-admission case changed nothing: $($case[0])"
        Assert-True ($null -ne (Get-PrimeAdmissionProblem $case[1])) "Release guard accepts a weakened admission: $($case[0])"
    }
    Assert-Contains $gate 'verify-rook-venv/Scripts/python.exe' 'Verifier interpreter must be the exact wheelhouse environment.'
    Assert-Contains $gate 'kernelLockSha256' 'Release admission must verify the Prime kernel lock SHA-256.'
    Assert-Contains $gate 'v0.10.8-kernel-wheelhouse' 'Release admission must verify every locked wheel inside the staged kernel wheelhouse.'
    foreach ($consumer in @($gate, (Get-Content -LiteralPath (Join-Path $RepoRoot 'scripts/deploy-local-testing.ps1') -Raw))) {
        foreach ($check in @('record["audit_site_packages"]', 'record["installer_tool"]["name"] == "uv"',
            'record["uv_install_offline_contract"] is True', 'record["uv_cache_removed_before_checks"] is True',
            'record["freeze_matches_locks"] is True', 'record["bytecode_compiled"] is True',
            'record["pip_check"] == "No broken requirements found."', 'record["import_record"]["origin"] == "site-packages"')) {
            Assert-Contains $consumer $check 'Both consumers must validate existing sealed-wheel verification results before runtime admission.'
        }
    }
    Assert-Contains $skill '"/DPrimeRuntimePayload=$PrimeRuntimePayload"' 'ISCC must receive the already verified payload.'
    Assert-Contains $skill '"/DPrimeRuntimeSchemaVersion=$PrimeRuntimeSchemaVersion"' 'ISCC must receive the selected Prime schema version.'
    Assert-Contains $skill '-PrimeRuntimeSchemaVersion $PrimeRuntimeSchemaVersion' 'Release guard must receive the selected Prime schema version.'
    Assert-Contains $content '#ifndef PrimeRuntimeSchemaVersion' 'Installer script must default PrimeRuntimeSchemaVersion cleanly.'
    Assert-Contains $content '#if PrimeRuntimeSchemaVersion == "2"' 'Installer script must gate v2 kernel wheelhouse and lockfile on schema 2.'
    Assert-True ($skill.IndexOf('<!-- prime-payload-admission -->') -lt $skill.IndexOf('## Step 6:')) 'Admission must precede source-path verification.'
}

Test-PrimeIncomingPromotionConsumers
Test-InstallerPackagesBundledPythonRuntime
function Test-StagedPrimeKernelWheelhouseMatchesLock {
    param([string]$Root = $RepoRoot)
    $lockPath = Join-Path $Root 'installer\python-runtime\requirements-prime-kernel-lock.txt'
    $wheelhouseDir = Join-Path $Root 'installer\runtime\prime\staging\v0.10.8-kernel-wheelhouse'
    Assert-True -Condition (Test-Path -LiteralPath $lockPath -PathType Leaf) -Message "Missing Prime kernel lock: $lockPath"
    Assert-True -Condition (Test-Path -LiteralPath $wheelhouseDir -PathType Container) -Message "Missing staged kernel wheelhouse: $wheelhouseDir"
    $lockedDigests = [regex]::Matches((Get-Content -LiteralPath $lockPath -Raw), '--hash=sha256:([0-9a-fA-F]{64})') | ForEach-Object { $_.Groups[1].Value.ToUpperInvariant() }
    Assert-True -Condition ($lockedDigests.Count -gt 0) -Message 'Prime kernel lock must declare SHA-256 wheel hashes.'
    $stagedDigests = @{}
    Get-ChildItem -LiteralPath $wheelhouseDir -Filter '*.whl' -File | ForEach-Object {
        $stagedDigests[(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToUpperInvariant()] = $_.Name
    }
    foreach ($digest in $lockedDigests) {
        Assert-True -Condition ($stagedDigests.ContainsKey($digest)) -Message "Staged kernel wheelhouse is missing locked digest $digest."
    }
}

function Invoke-BuiltPayloadSchemaGate {
    param(
        [ValidateSet('1', '2')]
        [string]$SchemaVersion,
        [string]$Root = $RepoRoot
    )
    Test-BuiltCompanionPayloadsExist -Root $Root
    if ($SchemaVersion -eq '2') {
        Test-StagedPrimeKernelWheelhouseMatchesLock -Root $Root
    }
}

function Test-PrimeSchemaBranchBehavior {
    $tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("rook-prime-schema-branch-" + [Guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path (Join-Path $tempRoot 'installer\python-runtime') -Force | Out-Null
        $lockSrc = Join-Path $RepoRoot 'installer\python-runtime\requirements-prime-kernel-lock.txt'
        $lockDst = Join-Path $tempRoot 'installer\python-runtime\requirements-prime-kernel-lock.txt'
        Copy-Item -LiteralPath $lockSrc -Destination $lockDst -Force

        # Populate minimal stub built payloads under $tempRoot so Invoke-BuiltPayloadSchemaGate runs end-to-end.
        foreach ($rel in @(
            'src\Rook\bin\Release\net8.0\Rook.rhp',
            'src\Rook\bin\Release\net8.0\RookCad.dll',
            'src\Rook\bin\Release\net8.0\RookBim.dll',
            'src\Rook\bin\Release\net7.0\Rook.rhp',
            'src\Rook\bin\Release\net48\Rook.rhp',
            'src\Rook\bin\Release\net48\RookBim.dll',
            'src\Rook\bin\Release\net48\Microsoft.Web.WebView2.Core.dll',
            'src\Rook\bin\Release\net48\runtimes\win-x64\native\WebView2Loader.dll',
            'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.dll',
            'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.deps.json',
            'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.Reader.dll',
            'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.Support.dll',
            'src\Rook.Gh2\bin\Release\net8.0-windows\Rook.Gh2.GraphRoots.dll',
            'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\examined-types-table.json',
            'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\limits.json',
            'src\Rook.Gh2\bin\Release\net8.0-windows\gh2-contracts\refusal-codes.json',
            'src\Rook.GhMedia\bin\Release\net8.0-windows\Rook.GhMedia.gha',
            'src\Rook.GhMedia\bin\Release\net8.0-windows\Rook.GhMedia.deps.json',
            'knowledge\gh2\manifest.json'
        )) {
            $dst = Join-Path $tempRoot $rel
            New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
            Set-Content -LiteralPath $dst -Value 'stub' -Encoding ASCII
        }
        Set-Content -LiteralPath (Join-Path $tempRoot 'src\Rook\bin\Release\net8.0\Rook.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net8.0"}}' -Encoding ASCII
        Set-Content -LiteralPath (Join-Path $tempRoot 'src\Rook\bin\Release\net7.0\Rook.runtimeconfig.json') -Value '{"runtimeOptions":{"tfm":"net7.0"}}' -Encoding ASCII

        # Schema 1 passes without v0.10.8-kernel-wheelhouse.
        Invoke-BuiltPayloadSchemaGate -SchemaVersion '1' -Root $tempRoot

        # Schema 2 fails when v0.10.8-kernel-wheelhouse is missing.
        $failedMissing = $false
        try {
            Invoke-BuiltPayloadSchemaGate -SchemaVersion '2' -Root $tempRoot
        } catch {
            $failedMissing = $_.Exception.Message -like '*Missing staged kernel wheelhouse*'
        }
        Assert-True -Condition $failedMissing -Message 'Schema 2 must fail when staged kernel wheelhouse is absent.'

        # Schema 2 passes when v0.10.8-kernel-wheelhouse matches the lockfile.
        $wheelhouseDir = Join-Path $tempRoot 'installer\runtime\prime\staging\v0.10.8-kernel-wheelhouse'
        New-Item -ItemType Directory -Path $wheelhouseDir -Force | Out-Null
        $dummyWheel = Join-Path $wheelhouseDir 'dummy_kernel-0.0.1-py3-none-any.whl'
        Set-Content -LiteralPath $dummyWheel -Value 'dummy-wheel' -Encoding ASCII
        $dummyHash = (Get-FileHash -LiteralPath $dummyWheel -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -LiteralPath $lockDst -Value "dummy-kernel==0.0.1 --hash=sha256:$dummyHash" -Encoding ASCII
        Invoke-BuiltPayloadSchemaGate -SchemaVersion '2' -Root $tempRoot
    } finally {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
function Test-InstallerIncludesExternalVisionCatalogs {
    $text = Get-Content -LiteralPath (Join-Path $RepoRoot 'installer/RookSetup.iss') -Raw
    foreach ($runtime in @('8', '7', '48')) {
        Assert-Contains -Text $text -Expected ('{#CompanionNet' + $runtime + 'Dir}\vision-models\fal\*.json') -Message 'Installer must package generic fal JSON for every runtime.'
    }
}
Test-InstallerIncludesExternalVisionCatalogs
Test-PublicInstallerDoesNotRequireUserPython
Test-InstallerDoesNotCollectApiKey
Test-InstallerFailsWhenPostInstallFails
Test-InstallerExplainsOfflineWheelhouseProgress
Test-UninstallUsesRecordedPrivatePython
Test-ChatServiceUserPythonFallbackIsDevOnly
Test-InstallerPackagesMultiRuntimeCompanionPayloads
Test-LegacyRuiInstallerMigrationIsExact
if (-not $SkipBuiltPayloadCheck) {
    Invoke-BuiltPayloadSchemaGate -SchemaVersion $PrimeRuntimeSchemaVersion -Root $RepoRoot
} else {
    Write-Host 'Skipping built companion payload presence checks (source-only preflight).'
}
Test-InstallerPackagesBundledFfmpegPayload
Test-InstallerPackagesPerHostNoticesAndCustody
Test-PrimeSchemaBranchBehavior
Test-FfmpegValidatorRequiresReleaseSourceBundleArgument
Test-FfmpegBuildScriptUsesAgentlessSignatureVerification
Test-FfmpegBuildRecipeTargetsOnlyFfmpegProgram
Test-InstallerRequiresNativePluginBuildOutput
Test-InstallerPackagesNativeVcRuntimeAppLocal
Test-InstallerPackagesOcctRuntimeAppLocal
Test-InstallerRegistersRhinoPluginFileNamesUnderPluginSubkey
Test-InstallerWritesRhinoPluginEnumerationMetadata
Test-InstallerBlocksWhenRhinoOrRevitAreRunning
Test-InstallerWarnsRegistrationIsPerWindowsUser
Test-InstallerVerifiesRhinoPluginRegistrationAfterInstall
Test-UninstallRemovesGeneratedRuntimeArtifacts
Test-PostInstallValidationUsesMultiRuntimeCompanionLayout
Test-ReleaseWorkflowDocsUseMultiRuntimeCompanionOutputs
Test-BuildReleaseDocsRequireBundledPythonPayload
Test-BuildReleaseWorkflowUsesWindowsPowerShellCommands
Test-BuildReleaseReferencesStaySynchronized
Test-BuildReleaseVersionBumpIncludesRookBim
Test-BuildReleaseWorkflowUsesReleaseBranchAndExactArtifacts
Test-BuildReleaseDocsRequirePerHostSmokeManifest
Test-BuildReleaseWorkflowPublishesFfmpegSourceBundle
Test-NativeReleaseBuildSelectsVcvarsToolset
Test-ReleaseArtifactValidatorExists
Test-NativePdbRequirementIsConsistent
Test-BuildReleaseDocsRequireFfmpegValidation
Test-LegacyGitHubReleaseWorkflowIsDisabled
Test-InstallerUsesRookProcessPreflight
Test-InstallerDeletesStaleChildChatManifests
Test-InstallerExactRefreshesPythonWheelhouse
Test-InstallerExactRefreshesPrimeKernelWheelhouse

function Test-InstallerWiresAntigravityComponentAndSharedAssets {
    $iss = Get-Content -LiteralPath $InstallerScript -Raw
    $codeInc = Get-Content -LiteralPath (Join-Path $RepoRoot 'installer\RookSetupCode.inc') -Raw

    Assert-Contains -Text $iss -Expected 'Name: "antigravity"; Description: "Antigravity plugin + MCP configuration + curated skills (requires MCP)"; Types: full custom' -Message 'Installer must define the antigravity component.'
    Assert-Contains -Text $iss -Expected 'Source: "AGENTS.md"; DestDir: "{localappdata}\Rook"; Components: codex antigravity; Flags: ignoreversion' -Message 'Installer must ship AGENTS.md for both codex and antigravity.'
    Assert-Contains -Text $iss -Expected 'ROOK_ANTIGRAVITY_POST_INSTALL.md"; DestDir: "{localappdata}\Rook"; Flags: ignoreversion' -Message 'Installer must deploy ROOK_ANTIGRAVITY_POST_INSTALL.md.'
    Assert-Contains -Text $iss -Expected 'Type: files; Name: "{localappdata}\Rook\ROOK_ANTIGRAVITY_POST_INSTALL.md"' -Message 'Uninstaller must clean ROOK_ANTIGRAVITY_POST_INSTALL.md.'
    Assert-Contains -Text $codeInc -Expected "WizardIsComponentSelected('antigravity')" -Message 'RookSetupCode.inc must handle the antigravity component.'
    Assert-Contains -Text $codeInc -Expected "TrySnapshotClientFile" -Message 'RookSetupCode.inc must perform checked preflight client snapshots.'
}

Test-InstallerWiresAntigravityComponentAndSharedAssets

Write-Host 'Release installer guard tests passed.'
