[CmdletBinding()]
param(
    [switch]$Play,
    [switch]$PrepareOnly,
    [string]$GamePath,
    [string]$SteamPath,
    [string]$DesktopPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$appId = '4001890'
$gameExe = 'How to Fish.exe'
$ownerId = 'com.ksanadock.gullsync.headonly.v1'
$private = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'GullSync\HeadOnly'))
$profileDir = Join-Path $private 'BepInEx'
$oldProfile = Join-Path $private 'previous-profile'
$launcherName = 'GullSyncLauncher.ps1'
$installedLauncher = Join-Path $private $launcherName
$desktopName = '渔力全开－仅换头'

function New-Folder([string]$Path) { [void][IO.Directory]::CreateDirectory($Path) }

function Assert-NotLink([string]$Path) {
    if (([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "检测到链接，已停止以保护原文件：$Path"
    }
}

function Resolve-Child([string]$Root, [string]$Relative) {
    $base = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    if ([IO.Path]::IsPathRooted($Relative) -or $Relative.Contains(':')) { throw "无效的文件名：$Relative" }
    $path = [IO.Path]::GetFullPath([IO.Path]::Combine($base, $Relative))
    if (!$path.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "文件超出目录：$Relative" }
    $current = $path
    while ($current.Length -ge $base.Length) {
        if ([IO.File]::Exists($current) -or [IO.Directory]::Exists($current)) { Assert-NotLink $current }
        if ($current -eq $base) { break }
        $current = [IO.Path]::GetDirectoryName($current)
    }
    return $path
}

function Copy-File([string]$From, [string]$To) {
    Assert-NotLink $From
    New-Folder ([IO.Path]::GetDirectoryName($To))
    [IO.File]::Copy($From, $To, $false)
}

function Get-PayloadHash([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-Package {
    $manifest = Resolve-Child $PSScriptRoot 'payload-sha256.tsv'
    $checked = 0
    foreach ($line in [IO.File]::ReadAllLines($manifest)) {
        if ($line -notmatch '^([a-fA-F0-9]{64})\t(.+)$') { throw '安装包校验清单格式不正确，请重新解压完整 ZIP。' }
        $hash = $Matches[1]
        $file = $Matches[2]
        $path = Resolve-Child $PSScriptRoot $file
        if (![IO.File]::Exists($path) -or (Get-PayloadHash $path) -ne $hash) {
            throw "安装包文件缺失或损坏：$file。请重新解压完整 ZIP。"
        }
        $checked++
    }
    if (!$checked) { throw '安装包校验清单为空。' }
}

function Copy-Settings([string]$From, [string]$To) {
    if (![IO.Directory]::Exists($From)) { return }
    Assert-NotLink $From
    New-Folder $To
    foreach ($path in [IO.Directory]::EnumerateFileSystemEntries($From)) {
        Assert-NotLink $path
        $dest = Join-Path $To ([IO.Path]::GetFileName($path))
        if ([IO.Directory]::Exists($path)) { Copy-Settings $path $dest }
        else { Copy-File $path $dest }
    }
}

function Install-Directory {
    $parentDir = [IO.Path]::GetDirectoryName($private)
    New-Folder $parentDir
    Assert-NotLink $parentDir
    $marker = Join-Path $private '.gullsync-owner'
    if ([IO.Directory]::Exists($private)) {
        Assert-NotLink $private
        if (![IO.File]::Exists($marker)) { throw "独立目录已被其他文件占用：$private" }
        Assert-NotLink $marker
        if ([IO.File]::ReadAllText($marker) -ne $ownerId) { throw "独立目录的所有者标记不匹配：$private" }
    } else {
        New-Folder $private
        [IO.File]::WriteAllText($marker, $ownerId)
    }
}

function Remove-PrivateTree([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $name = [IO.Path]::GetFileName($full)
    if ([IO.Path]::GetDirectoryName($full) -ne $private -or ($name -ne 'previous-profile' -and $name -notmatch '^stage-[a-f0-9]{32}$')) {
        throw "无法确认待清理的独立目录：$full"
    }
    if (![IO.Directory]::Exists($full)) { return }
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($full)
    while ($pending.Count) {
        $dir = $pending.Pop()
        Assert-NotLink $dir
        foreach ($path in [IO.Directory]::EnumerateFileSystemEntries($dir)) {
            Assert-NotLink $path
            if ([IO.Directory]::Exists($path)) { $pending.Push($path) }
        }
    }
    Remove-Item -LiteralPath $full -Recurse -Force
}

function Find-Steam {
    if ($SteamPath) {
        $exe = [IO.Path]::GetFullPath($SteamPath)
        if ([IO.Directory]::Exists($exe)) { $exe = Join-Path $exe 'steam.exe' }
        if ([IO.File]::Exists($exe)) { return $exe }
        throw "找不到 Steam：$exe"
    }
    $client = Get-Process -Name steam -ErrorAction SilentlyContinue | Select-Object -First 1
    $candidates = @(
        if ($client -and $client.Path) { $client.Path }
        foreach ($key in 'HKCU:\Software\Valve\Steam','HKLM:\SOFTWARE\WOW6432Node\Valve\Steam','HKLM:\SOFTWARE\Valve\Steam') {
            $entry = Get-Item -LiteralPath $key -ErrorAction SilentlyContinue
            if (!$entry) { continue }
            foreach ($field in 'SteamPath','InstallPath') {
                $value = $entry.GetValue($field)
                if ($value) { Join-Path $value 'steam.exe' }
            }
        }
        if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Steam\steam.exe' }
    )
    foreach ($exe in $candidates) {
        if ([IO.File]::Exists($exe)) { return [IO.Path]::GetFullPath($exe) }
    }
    throw '找不到 Steam 客户端。请先安装并登录 Steam。'
}

function Find-Game([string]$SteamExe) {
    $steamDir = [IO.Path]::GetDirectoryName($SteamExe)
    $override = if ($GamePath) { [IO.Path]::GetFullPath($GamePath).TrimEnd('\') }
    if ($override -and [IO.File]::Exists($override)) { $override = [IO.Path]::GetDirectoryName($override) }
    $folders = @($steamDir)
    $libraries = Join-Path $steamDir 'steamapps\libraryfolders.vdf'
    if ([IO.File]::Exists($libraries)) {
        foreach ($match in [regex]::Matches([IO.File]::ReadAllText($libraries), '(?im)^\s*"(?:path|\d+)"\s*"([^"]+)"\s*$')) {
            $library = $match.Groups[1].Value.Replace('\\','\')
            if ([IO.Path]::IsPathRooted($library)) { $folders += $library }
        }
    }
    foreach ($folder in ($folders | Select-Object -Unique)) {
        $apps = Join-Path $folder 'steamapps'
        $acf = Join-Path $apps "appmanifest_$appId.acf"
        if (![IO.File]::Exists($acf)) { continue }
        $contents = [IO.File]::ReadAllText($acf)
        if ($contents -notmatch '(?im)^\s*"installdir"\s*"([^"\\/]+)"') { continue }
        $installDir = Join-Path (Join-Path $apps 'common') $Matches[1]
        foreach ($dir in (Join-Path $installDir 'How to Fish'),$installDir) {
            if ((!$override -or $override -eq $dir) -and [IO.File]::Exists((Join-Path $dir $gameExe))) {
                return $dir
            }
        }
    }
    throw '没有在 Steam 库找到已安装的《渔力全开》。请在 Steam 安装并完成更新后重试。'
}

function Install-DirectorPayload([string]$DirectorDir, [string]$Destination) {
    if (![IO.Directory]::Exists($DirectorDir)) { return }
    $scripts = 'director_tools.mjs','director_codex.mjs','director_gemini.mjs','director_account.mjs','director_scene_program.mjs',
        'director_asset.mjs','director_mesh.mjs','prototype_hydrogen.mjs','three_script_export.mjs','three_script_runtime.mjs',
        'AssetConverter.exe','package.json','package-lock.json'
    $prefix = 'BepInEx/plugins/GullSync/director/'
    $manifest = Resolve-Child $PSScriptRoot 'payload-sha256.tsv'
    foreach ($line in [IO.File]::ReadAllLines($manifest)) {
        $relative = ($line -split "`t", 2)[1]
        if (!$relative -or !$relative.StartsWith($prefix, [StringComparison]::Ordinal)) { continue }
        $item = $relative.Substring($prefix.Length)
        if ($scripts -cnotcontains $item) {
            $segments = $item.Split('/')
            if ($segments.Length -lt 3 -or $segments[0] -cne 'node_modules' -or
                ($segments | Where-Object { $_ -notmatch '^[a-zA-Z0-9_@-][a-zA-Z0-9_@.-]*$' })) {
                throw "导演运行时文件名无效：$item"
            }
        }
        Copy-File (Resolve-Child $DirectorDir $item) (Resolve-Child $Destination $item)
    }
}

function Install-Payload([string]$RuntimeDir, [string]$PluginDir, [string]$Destination) {
    $core = '0Harmony','0Harmony20','BepInEx','BepInEx.Harmony','BepInEx.Preloader','HarmonyXInterop',
        'Mono.Cecil','Mono.Cecil.Mdb','Mono.Cecil.Pdb','Mono.Cecil.Rocks','MonoMod.RuntimeDetour','MonoMod.Utils'
    foreach ($dll in $core) { Copy-File (Resolve-Child $RuntimeDir "BepInEx\core\$dll.dll") (Join-Path $Destination "core\$dll.dll") }
    $catalog = Resolve-Child $PluginDir 'heads.tsv'
    $headFiles = @('GullSync.dll','heads.tsv')
    foreach ($line in [IO.File]::ReadAllLines($catalog)) {
        if ($line.Trim() -eq '') { continue }
        $id = ($line -split "`t", 2)[0]
        if ($id -cnotmatch '^[a-z0-9_-]{1,64}$') { throw "头像清单中的 ID 无效：$id" }
        $headFiles += "$id.gull"
        foreach ($suffix in '.SOURCE.md','.CREDIT.txt') {
            if ([IO.File]::Exists((Resolve-Child $PluginDir ($id + $suffix)))) { $headFiles += ($id + $suffix) }
        }
    }
    foreach ($file in $headFiles) { Copy-File (Resolve-Child $PluginDir $file) (Join-Path $Destination "plugins\GullSync\$file") }
    foreach ($file in 'local-service\Start-FishDesk.cmd','local-service\Start-FishDesk.ps1',
        'local-service\FishDeskServer.cs','local-service\GlbModel.cs','local-service\index.html','examples\bomb-fish.glb') {
        Copy-File (Resolve-Child $PluginDir $file) (Join-Path $Destination "plugins\GullSync\$file")
    }
    Install-DirectorPayload (Resolve-Child $PluginDir 'director') (Join-Path $Destination 'plugins\GullSync\director')
    $assetLibrary = Resolve-Child $PluginDir 'catch-library'
    if ([IO.Directory]::Exists($assetLibrary)) {
        $targetLibrary = Join-Path $Destination 'plugins\GullSync\catch-library'
        foreach ($file in [IO.Directory]::EnumerateFiles($assetLibrary)) {
            $name = [IO.Path]::GetFileName($file)
            if ($name -notmatch '^(catalog\.tsv|semantic-catalog\.json|semantic-sizes\.tsv|[a-zA-Z0-9_.-]+\.(gull|jpg|txt|md))$') {
                throw "道具库文件名无效：$name"
            }
            Copy-File $file (Join-Path $targetLibrary $name)
        }
    }
}

# The native loader is shared with the installed game's other entry points.
# Never replace a proxy or rewrite an existing Doorstop configuration.
function Test-SharedLoader([string]$Folder) {
    # UnityPlayer loads these proxy names. Match shipped DLLs by content so
    # an unrelated native mod at the same name is never treated as Doorstop.
    $v4 = @(
        'd3b62f4c9c3e2196ef82603c52d6b98c043a0d6c125c081fd33d7ca3798b41b8',
        '93406d0a02e7c164b89828cbfe3b289930a112d2eca50bd4a52e72ece169e6a8',
        'c8d4f45ca81979acda889aaa1b4334e010b70e4c3960b15d323d2829ab424257',
        '8c6cdbc38836dee87e3368f5de1994d7c0ccebf29e4ce7aba3c0981f9375412c',
        '0f39399eba05dea9419781187ae2a6b0555afcdf1859f1319b6213be7729013b'
    )
    $v3 = 'cf9dd372ca0ddbe01153502c49f8f756197bb260001792fe766f6c0242dc7fc0'
    $proxy = Join-Path $Folder 'winhttp.dll'
    foreach ($name in 'winhttp.dll','version.dll','winmm.dll') {
        $path = Join-Path $Folder $name
        if (![IO.File]::Exists($path)) { continue }
        $hash = Get-PayloadHash $path
        if ($v4 -contains $hash) { return 4 }
        if ($hash -eq $v3) { return 3 }
    }
    if ([IO.File]::Exists($proxy) -or [IO.Directory]::Exists($proxy)) {
        throw '游戏目录中的 winhttp.dll 已被其他加载器占用。已保留原文件。换头入口支持官方 Windows x64 BepInEx 5.4.20～5.4.22 及 5.4.23.2～5.4.23.6 的 Doorstop 加载器。'
    }
    $config = Resolve-Child $Folder 'doorstop_config.ini'
    if ([IO.Directory]::Exists($config)) { throw 'doorstop_config.ini 被一个目录占用，无法安全地安装加载器。' }
    if ([IO.File]::Exists($config)) {
        # Avoid activating an orphaned configuration on ordinary Steam launches.
        $ini = [IO.File]::ReadAllText($config)
        $header = [regex]::Match($ini,'(?ims)^\s*\[General\]\s*$([^\[]*)')
        $switches = [regex]::Matches($header.Groups[1].Value,'(?im)^\s*enabled[ \t]*=[ \t]*([^\s#;]+)')
        if ($switches.Count -ne 1 -or $switches[0].Groups[1].Value -ne 'false') {
            throw '游戏已有 Doorstop 配置但缺少兼容加载器。添加加载器可能改变原启动方式。已保留原配置，请使用原 MOD 管理器恢复配套加载器后重试。'
        }
    }
    return 0
}

function Enable-SharedLoader([string]$Folder, [string]$RuntimeDir) {
    if (Test-SharedLoader $Folder) { return }
    $proxy = Join-Path $Folder 'winhttp.dll'
    $config = Join-Path $Folder 'doorstop_config.ini'
    $tag = [guid]::NewGuid().ToString('N')
    $tmpProxy = Join-Path $Folder ("gullsync-$tag.tmp")
    $tmpConfig = Join-Path $Folder ("gullsync-config-$tag.tmp")
    $createdConfig = $false
    $target = Join-Path $profileDir 'core\BepInEx.Preloader.dll'
    $disabled = "[General]`r`nenabled = false`r`ntarget_assembly=$target`r`n"
    try {
        Copy-File (Resolve-Child $RuntimeDir 'winhttp.dll') $tmpProxy
        if (![IO.File]::Exists($config)) {
            [IO.File]::WriteAllText($tmpConfig,$disabled,[Text.Encoding]::Unicode)
            [IO.File]::Move($tmpConfig,$config)
            $createdConfig = $true
        }
        if (!(Test-SharedLoader $Folder)) { [IO.File]::Move($tmpProxy,$proxy) }
    } catch {
        if ($createdConfig -and ![IO.File]::Exists($proxy) -and [IO.File]::Exists($config) -and [IO.File]::ReadAllText($config) -ceq $disabled) {
            [IO.File]::Delete($config)
        }
        throw
    } finally {
        [IO.File]::Delete($tmpConfig)
        [IO.File]::Delete($tmpProxy)
    }
}

function Install-Profile([string]$Folder) {
    $stage = Join-Path $private ('stage-' + [guid]::NewGuid().ToString('N'))
    New-Folder $stage
    try {
        Install-Payload (Resolve-Child $PSScriptRoot 'runtime') (Resolve-Child $PSScriptRoot 'BepInEx\plugins\GullSync') $stage
        if ([IO.Directory]::Exists($profileDir)) {
            Copy-Settings (Resolve-Child $profileDir 'config') (Join-Path $stage 'config')
        }
        Enable-SharedLoader $Folder (Resolve-Child $PSScriptRoot 'runtime')
        if ([IO.Directory]::Exists($profileDir)) { [IO.Directory]::Move($profileDir, $oldProfile) }
        try { [IO.Directory]::Move($stage, $profileDir) }
        catch {
            if ([IO.Directory]::Exists($oldProfile) -and ![IO.Directory]::Exists($profileDir)) { [IO.Directory]::Move($oldProfile, $profileDir) }
            throw
        }
        Remove-PrivateTree $oldProfile
    } finally { Remove-PrivateTree $stage }
}

function Update-Launcher {
    $files = @($launcherName)
    $licDir = Resolve-Child $PSScriptRoot 'licenses'
    $files += @(Get-ChildItem -LiteralPath $licDir -Filter '*.txt' -File | ForEach-Object { 'licenses\' + $_.Name })
    foreach ($file in $files) {
        $src = Resolve-Child $PSScriptRoot $file
        $dest = Resolve-Child $private $file
        New-Folder ([IO.Path]::GetDirectoryName($dest))
        $tmp = Join-Path $private ('install-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            Copy-File $src $tmp
            if ([IO.File]::Exists($dest)) { [IO.File]::Replace($tmp,$dest,[System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($tmp,$dest) }
        } finally { [IO.File]::Delete($tmp) }
    }
}

function Install-Shortcut([string]$SteamExe, [string]$GameDir) {
    $dir = if ($DesktopPath) { [IO.Path]::GetFullPath($DesktopPath) } else { [Environment]::GetFolderPath('DesktopDirectory') }
    New-Folder $dir
    $shell = New-Object -ComObject WScript.Shell
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argsLine = '-NoLogo -NoProfile -ExecutionPolicy Bypass -STA -File "{0}" -Play' -f $installedLauncher
    $legacyArgs = '-applaunch 4001890 --doorstop-enabled true --doorstop-target-assembly "{0}"' -f (Join-Path $env:LOCALAPPDATA 'GullSync\HowToFish\BepInEx\core\BepInEx.Preloader.dll')
    $oldLauncher = Join-Path $env:LOCALAPPDATA 'GullSync\Standalone\GullSyncLauncher.ps1'
    $oldArgs = '-NoLogo -NoProfile -ExecutionPolicy Bypass -STA -File "{0}" -Play' -f $oldLauncher
    for ($n=1; ; $n++) {
        $name = if ($n -eq 1) { $desktopName } else { "$desktopName ($n)" }
        $dest = Join-Path $dir ($name + '.lnk')
        if ([IO.Directory]::Exists($dest)) { continue }
        if ([IO.File]::Exists($dest)) {
            Assert-NotLink $dest
            $existing = $shell.CreateShortcut($dest)
            $ours = $existing.TargetPath -eq $powershell -and $existing.Arguments -in @($argsLine,$oldArgs)
            $legacy = $existing.TargetPath -eq $SteamExe -and $existing.Arguments -eq $legacyArgs
            if (!$ours -and !$legacy) { continue }
        }
        $tempLink = Join-Path $dir ('GullSync-' + [guid]::NewGuid().ToString('N') + '.lnk')
        try {
            $shortcut = $shell.CreateShortcut($tempLink)
            $shortcut.TargetPath = $powershell
            $shortcut.Arguments = $argsLine
            $shortcut.IconLocation = ('"{0}",0' -f (Join-Path $GameDir $gameExe))
            $shortcut.WorkingDirectory = $private
            $shortcut.Description = '仅加载 GullSync 换头 MOD'
            $shortcut.WindowStyle = 7
            $shortcut.Save()
            if ([IO.File]::Exists($dest)) { [IO.File]::Replace($tempLink,$dest,[System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($tempLink,$dest) }
            return $dest
        } finally { [IO.File]::Delete($tempLink) }
    }
}

function Test-SteamReady {
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $client = Get-Process -Name steam -ErrorAction SilentlyContinue |
        Where-Object SessionId -eq $session | Select-Object -First 1
    $user = Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\Valve\Steam\ActiveProcess' -Name ActiveUser -ErrorAction SilentlyContinue
    return $null -ne $client -and $null -ne $user -and $user -ne 0
}

$mutex = New-Object Threading.Mutex($false,'Local\GullSyncHeadOnlyInstaller')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw '安装或启动正在进行，请稍候再试。' }
    if (!$PrepareOnly -and (Get-Process -Name 'How to Fish' -ErrorAction SilentlyContinue)) { throw '请先退出正在运行的《渔力全开》，再打开仅换头入口。' }
    if (!$Play) { Test-Package }
    $steam = Find-Steam
    $source = Find-Game $steam
    $loaderReady = Test-SharedLoader $source
    Install-Directory
    [void](Resolve-Child $private 'BepInEx')
    [void](Resolve-Child $private 'previous-profile')
    if ([IO.Directory]::Exists($oldProfile) -and ![IO.Directory]::Exists($profileDir)) { [IO.Directory]::Move($oldProfile,$profileDir) }
    Remove-PrivateTree $oldProfile
    if (!$Play) {
        Install-Profile $source
        Update-Launcher
        $lnk = Install-Shortcut $steam $source
        Write-Output "安装完成。请从桌面启动：$lnk"
    } else {
        if (!$loaderReady) { throw 'Steam 游戏目录缺少换头启动所需的加载器，请从压缩包重新运行「一键安装换头」。' }
        $preloader = Resolve-Child $profileDir 'core\BepInEx.Preloader.dll'
        if (![IO.File]::Exists($preloader)) { throw '换头运行环境不完整，请重新运行换头安装包。' }
        $flags = if ($loaderReady -eq 3) { '--doorstop-enable true --doorstop-target' } else { '--doorstop-enabled true --doorstop-target-assembly' }
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = Join-Path $source $gameExe
        $info.Arguments = '{0} "{1}"' -f $flags,$preloader
        $info.WorkingDirectory = $source
        $info.UseShellExecute = $false
        # Steam can inherit Doorstop's disable marker from another game process.
        # Launch with the current profile's flags and a clean child environment.
        foreach ($variable in 'DOORSTOP_DISABLE','DOORSTOP_INITIALIZED') {
            $info.EnvironmentVariables.Remove($variable)
        }
        $info.EnvironmentVariables['SteamAppId'] = $appId
        $info.EnvironmentVariables['SteamGameId'] = $appId
        if ($PrepareOnly) {
            Write-Output ('"{0}" {1}' -f $info.FileName,$info.Arguments)
            Write-Output ("工作目录：{0}" -f $info.WorkingDirectory)
        } else {
            if (!(Test-SteamReady)) {
                $client = New-Object Diagnostics.ProcessStartInfo
                $client.FileName = $steam
                $client.WorkingDirectory = [IO.Path]::GetDirectoryName($steam)
                $client.UseShellExecute = $false
                foreach ($variable in 'DOORSTOP_DISABLE','DOORSTOP_INITIALIZED','SteamAppId','SteamGameId') {
                    $client.EnvironmentVariables.Remove($variable)
                }
                [Diagnostics.Process]::Start($client).Dispose()
                $deadline = [DateTime]::UtcNow.AddSeconds(18)
                while (!(Test-SteamReady) -and [DateTime]::UtcNow -lt $deadline) {
                    Start-Sleep -Milliseconds 350
                }
                if (!(Test-SteamReady)) { throw '请先登录 Steam，再点一次「渔力全开－仅换头」。' }
            }
            [Diagnostics.Process]::Start($info).Dispose()
        }
    }
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    if ($Play -and !$PrepareOnly) {
        Add-Type -AssemblyName System.Windows.Forms
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message,$desktopName,'OK','Error')
    }
    exit 1
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
