# Shared settings and helpers for the DiffusionNexus stable build scripts.
# Dot-sourced by build.ps1 - not meant to be run on its own.

$ErrorActionPreference = 'Stop'

# PowerShell 7.4+ turns a non-zero native exit code into a thrown exception. We check
# $LASTEXITCODE ourselves so the failure prints as a readable message, not a stack trace.
if (Test-Path Variable:\PSNativeCommandUseErrorActionPreference) {
    $PSNativeCommandUseErrorActionPreference = $false
}

$script:RepoRoot  = Split-Path -Parent $PSScriptRoot
$script:Solution  = Join-Path $RepoRoot 'DiffusionNexus.sln'
$script:UiProject = Join-Path $RepoRoot 'DiffusionNexus.UI\DiffusionNexus.UI.csproj'

# Every stable build gets a folder of its own under this root, named after the app and the version it
# was built at: E:\StableVersion\DiffusionNexus-0.11.0.2483. Older versions stay beside it.
# E:\StableVersion\DiffusionNexus is a junction to the newest one.
#
# The version is the Major.Minor.Build the next release will get (Get-ReleaseVersion, the same one
# release.yml uses) plus the number of commits on develop, stamped for the build only. Nothing is
# committed or pushed: develop takes commits only through PRs, and release.yml stamps its own
# revision on main the same way, from the run number. A commit count only grows on develop, so every new develop commit gets a new
# folder, and building the same commit twice is refused.
#
# The database and the settings live in %LocalAppData%\DiffusionNexus whichever folder the app
# runs from. Two things of the user's are written next to the exe: the Diffusion Canvas outputs
# folder (OutputsFolderRegistrar) and LoRA sort's mappings.xml (CustomTagMapXmlService). Those go
# to the shared data folder beside the versions, so a new version folder holds program files only.
$script:AppName            = 'DiffusionNexus'
$script:DefaultInstallRoot = 'E:\StableVersion'
# The user environment variable that names another stable root on this PC, for all the apps' scripts
# at once (#707). CodeSwitchX sets it in Settings > Yard, and its Yard reads this line and the one
# above as plain text.
$script:InstallRootVariable = 'STABLE_VERSION_ROOT'
$script:ReleaseBranch      = 'develop'
$script:PropsPath          = Join-Path $RepoRoot 'Directory.Build.props'
$script:AppExeName         = 'DiffusionNexus.UI.exe'
$script:ShortcutName       = 'Diffusion Nexus.lnk'
$script:OutputsName        = 'outputs'
$script:MappingsName       = 'mappings.xml'
# A database next to the exe is used instead of the one in %LocalAppData% (DiffusionNexusCoreDbContext,
# portable mode). SQLite keeps -wal and -shm files beside it.
$script:DatabaseName       = 'Diffusion_Nexus-core.db'

# build.ps1 drops this in the install folder. Nothing is ever deleted from a folder that does
# not carry it, so a mistyped -InstallDir cannot take out a neighbouring release.
$script:InstallMarkerName = 'diffusionnexus-install.json'

# A folder for a test build, as the messages suggest one. On the Windows drive, which every PC has.
$script:OneOffExample = "$env:SystemDrive\Builds\$AppName-test"
# The same for the stable root: a fixed D:\ could be the very drive that is missing.
$script:RootExample = "$env:SystemDrive\StableVersion"

function Write-Step { param([string]$Message) Write-Host ""; Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Note { param([string]$Message) Write-Host "    $Message" -ForegroundColor DarkGray }
function Write-Ok   { param([string]$Message) Write-Host "    [ok] $Message" -ForegroundColor Green }
function Write-Warn { param([string]$Message) Write-Host "    [!]  $Message" -ForegroundColor Yellow }

function Fail {
    param([string]$Message, [string[]]$Hints)
    Write-Host ""
    Write-Host "    [x] $Message" -ForegroundColor Red
    foreach ($hint in $Hints) { Write-Host "        $hint" -ForegroundColor Yellow }
    Write-Host ""
    exit 1
}

# The stable root of this PC: what the user environment variable says, else the default. Only the
# saved value counts, never this process's copy of it: a terminal or an app that was open before the
# variable changed, or was taken away, still hands its old copy down, and the build would go to
# another folder than the one CodeSwitchX's Yard looks in.
function Get-StableRoot {
    param([string]$Variable, [string]$Default)
    $saved = "$([Environment]::GetEnvironmentVariable($Variable, 'User'))".Trim()
    if ($saved) { return $saved }
    return $Default
}
# The root without the variable is kept: builds made before it was set are still there, and so is the
# user's data, so it stays closed to one-off builds.
$script:BuiltInInstallRoot = $DefaultInstallRoot
$script:DefaultInstallRoot = Get-StableRoot $InstallRootVariable $DefaultInstallRoot

# A variable that names no full path would mean another folder for every folder the script is run
# from. Asked by build.ps1, not while this file loads: an exit in a dot-sourced file need not end the
# script, and release.yml loads this file too.
function Assert-StableRootSetting {
    if ($DefaultInstallRoot -match '^([A-Za-z]:[\\/]|[\\/]{2})') { return }
    Fail "The environment variable $InstallRootVariable says '$DefaultInstallRoot', which is not a full path." @(
        "Set it to a folder such as ${RootExample}: in CodeSwitchX under Settings > Yard, or with",
        "  [Environment]::SetEnvironmentVariable('$InstallRootVariable', '$RootExample', 'User')"
    )
}

# The nearest folder from this one up to the drive that a build was installed in, or $null. Asked by the
# marker's ending, so every app's install counts, and by what is in it: a file npm wrote does not. The
# way as it is written and the real one are both walked: the current link has the marker in it, and a link
# into a version hides the folders above.
function Get-InstallAbove {
    param([string]$Path)
    foreach ($start in (Resolve-FullPath $Path), (Resolve-RealPath $Path)) {
        for ($folder = $start; $folder; $folder = [System.IO.Path]::GetDirectoryName($folder)) {
            $marker = Get-ChildItem -LiteralPath $folder -Filter '*-install.json' -File -Force -ErrorAction SilentlyContinue |
                Where-Object { (Get-Content -LiteralPath $_.FullName -Raw -ErrorAction SilentlyContinue) -match '"installedAt"' }
            if ($marker) { return $folder }
        }
    }
    return $null
}

# Before anything is built: the root has to be there, outside the repo, and on a drive that can hold
# the links. A network share and an exFAT drive cannot hold a junction, and without this every build
# would build, test and publish and only then fail. So one is made and taken away again.
function Assert-InstallRootUsable {
    param([string]$InstallRoot)
    $hints = @(
        "Choose another folder for this PC: in CodeSwitchX under Settings > Yard, or with",
        "  [Environment]::SetEnvironmentVariable('$InstallRootVariable', '$RootExample', 'User')",
        "Nothing was built."
    )
    $top = [System.IO.Path]::GetPathRoot($InstallRoot)
    if (-not (Test-Path -LiteralPath $top)) {
        Fail "Stable builds go to $InstallRoot, and this PC cannot open $top." $hints
    }
    if (Test-PathUnder $InstallRoot $RepoRoot -OrEqual) {
        Fail "Stable builds go to $InstallRoot, which is inside the repo ($RepoRoot)." (
            @("Publishing into the repo makes every later build copy the last build into itself.") + $hints)
    }
    $install = Get-InstallAbove $InstallRoot
    if ($install) {
        Fail "Stable builds go to $InstallRoot, which is in an installed version ($install)." (
            @("The new version would go with that one when you delete it, and so would your data beside it.") + $hints)
    }
    $current = Get-CurrentLinkPath $InstallRoot
    if ((Test-Path -LiteralPath $current) -and -not (Get-DirectoryLinkTarget $current)) {
        if ((Test-OurInstall $current) -or -not (Test-DirectoryHasContent $current)) {
            Fail "Stable builds go to $InstallRoot, and $current is a folder there, not the link to the newest version." (
                @("A copy of the stable folder turns that link into a folder. Look for images in its $OutputsName and for its $MappingsName before you delete it,",
                "take what you want to keep out of it, delete it, then run the build again.") + $hints)
        }
        Fail "Stable builds go to $InstallRoot, and $current is a folder of its own there, not the link to the newest version." (
            @("With a root such as D:\Repos it is a clone of this repo. The link could not be made, and CodeSwitchX's Yard would not see the build.") + $hints)
    }
    $probe = Join-Path $InstallRoot "$AppName-link-test-$PID"
    try {
        # Not New-Item: Windows PowerShell 5.1 refuses a drive root there, also one that exists.
        [System.IO.Directory]::CreateDirectory($InstallRoot) | Out-Null
        New-Item -ItemType Junction -Path $probe -Target $InstallRoot | Out-Null
    }
    catch {
        Fail "Stable builds go to $InstallRoot, and no folder link can be made there - $($_.Exception.Message)" (
            @("The Start Menu entry opens the newest version through such a link. A network share and an exFAT drive cannot hold one.") + $hints)
    }
    try { Remove-DirectoryLink $probe }
    catch {
        Fail "The trial link $probe could not be removed - $($_.Exception.Message)" @(
            "Delete that link by hand (the link only, it points at the folder it is in), then run the build again.",
            "Nothing was built."
        )
    }
}

# A path as it is typed behind a switch. In double quotes, which PowerShell and a Command Prompt both take off;
# in single quotes only a path PowerShell would change inside double ones. Without a backslash at its end: on
# the way through build.cmd, \" would be a quote in the path.
function Format-PathArgument {
    param([string]$Path)
    if ($Path.Length -le 3) { return $Path }   # C:\ keeps its backslash: C: alone is the current folder there
    $Path = $Path.TrimEnd('\')
    if ($Path -match '[$`]') { return "'" + $Path.Replace("'", "''") + "'" }
    return '"' + $Path + '"'
}

# Absolute path, with no requirement that it already exists.
function Resolve-FullPath {
    param([string]$Path)
    return [System.IO.Path]::GetFullPath([System.IO.Path]::Combine((Get-Location).ProviderPath, $Path))
}

# The compiled helper behind Resolve-RealPath and Get-FolderId. A type added with Add-Type stays in
# the PowerShell window until it closes, so the name is this repo's own and carries a number: change
# the number whenever the C# changes, or a window that ran an older copy keeps using that one. The
# C# is kept to what Windows PowerShell 5.1 compiles.
function Get-PathInfoType {
    $name = 'DiffusionNexus.BuildScripts.PathInfoV3'
    if (-not ($name -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiffusionNexus.BuildScripts
{
    public static class PathInfoV3
    {
        // Pack = 4: the FILETIMEs in BY_HANDLE_FILE_INFORMATION are two DWORDs, aligned on 4 bytes.
        // As 8-aligned longs every later field moved, the volume serial read as 0, and C:\ and E:\
        // got the same ID.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct FileInformation
        {
            public uint Attributes;
            public long Created;
            public long Accessed;
            public long Written;
            public uint VolumeSerial;
            public uint SizeHigh;
            public uint SizeLow;
            public uint Links;
            public uint IndexHigh;
            public uint IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

        // No access asked for, every kind of sharing allowed, and BACKUP_SEMANTICS so a folder opens.
        private static SafeFileHandle Open(string path)
        {
            return CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        }

        public static string RealPath(string path)
        {
            using (SafeFileHandle handle = Open(path))
            {
                if (handle.IsInvalid) { return null; }
                StringBuilder buffer = new StringBuilder(4096);
                uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= buffer.Capacity) { return null; }
                string real = buffer.ToString();
                if (real.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) { return @"\\" + real.Substring(8); }
                if (real.StartsWith(@"\\?\", StringComparison.Ordinal)) { return real.Substring(4); }
                return real;
            }
        }

        // Which file or folder it is, however the path is spelled: the serial number of the volume
        // and the number of the file on that volume.
        public static string Id(string path)
        {
            using (SafeFileHandle handle = Open(path))
            {
                if (handle.IsInvalid) { return null; }
                FileInformation information;
                if (!GetFileInformationByHandle(handle, out information)) { return null; }
                return information.VolumeSerial.ToString("x8") + ":" + information.IndexHigh.ToString("x8") + information.IndexLow.ToString("x8");
            }
        }
    }
}
'@
    }
    return ($name -as [type])
}

# The path with every alias taken out of it: an 8.3 name (E:\STABLE~1), a junction or symlink, a
# subst drive. Windows only resolves those for something that exists, so the nearest existing
# ancestor is asked and whatever is not there yet is put back on the end. Falls back to the plain
# full path when Windows cannot say.
function Resolve-RealPath {
    param([string]$Path)
    $full = Resolve-FullPath $Path
    $existing = $full
    $missing  = @()
    while ($existing -and -not (Test-Path -LiteralPath $existing)) {
        $missing  = @([System.IO.Path]::GetFileName($existing.TrimEnd('\'))) + $missing
        $existing = [System.IO.Path]::GetDirectoryName($existing.TrimEnd('\'))
    }
    if (-not $existing) { return $full }
    $real = (Get-PathInfoType)::RealPath($existing)
    if (-not $real) { return $full }
    foreach ($name in $missing) { $real = Join-Path $real $name }
    return $real
}

# Which file or folder a path leads to, as an ID that is the same through every spelling of it, or
# $null for something that does not exist. A real path cannot do this for a share that leads back
# to this PC: \\localhost\E$\StableVersion stays a share path, and only the ID says it is
# E:\StableVersion. Two hard links of one file have the same ID too.
function Get-FolderId {
    param([string]$Path)
    return (Get-PathInfoType)::Id((Resolve-FullPath $Path))
}

# True when two paths lead to the same file or folder, whether or not it exists yet.
function Test-SamePath {
    param([string]$Path, [string]$Other)
    if ((Resolve-RealPath $Path).TrimEnd('\') -ieq (Resolve-RealPath $Other).TrimEnd('\')) { return $true }
    $id = Get-FolderId $Path
    return ($null -ne $id) -and ($id -eq (Get-FolderId $Other))
}

# Asks where the path really goes, not how it is spelled, so an alias of the parent is still under
# it, whether or not the folder itself exists yet. Two questions, because each sees what the other
# cannot: the real path takes out an 8.3 name (E:\STABLE~1), a junction and a subst drive; the ID
# of each folder above the path catches a share or a mapped drive that leads back to this PC.
function Test-PathUnder {
    param([string]$Path, [string]$Parent, [switch]$OrEqual)
    # Names of their own: PowerShell ignores case, so a local $parent would be the parameter $Parent,
    # and the ID below would be asked of the trimmed path. For a drive root that is "E:", which
    # Windows reads as the current folder on E:, not as E:\.
    $realPath   = (Resolve-RealPath $Path).TrimEnd('\')
    $realParent = (Resolve-RealPath $Parent).TrimEnd('\')
    if ($OrEqual -and $realPath.Equals($realParent, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    if ($realPath.StartsWith($realParent + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }

    $parentId = Get-FolderId $Parent
    if (-not $parentId) { return $false }
    # Untrimmed for the same reason: a drive root stays E:\, never E:.
    $folder = Resolve-FullPath $Path
    if (-not $OrEqual) { $folder = [System.IO.Path]::GetDirectoryName($folder.TrimEnd('\')) }
    while ($folder) {
        if ((Get-FolderId $folder) -eq $parentId) { return $true }
        $folder = [System.IO.Path]::GetDirectoryName($folder.TrimEnd('\'))
    }
    return $false
}

# True for a folder name that is one of our version folders: the app name, a dash and a digit.
# E:\StableVersion also holds DiffusionNexus-installer-2.0 and DiffusionNexus-data, which are not.
function Test-VersionFolderName {
    param([string]$Name)
    return $Name -match ('^' + [regex]::Escape($AppName) + '-\d')
}

# True for a file directly in one of our versioned folders: the folder directly under the root, named
# as a version and with our marker in it. The marker is asked for because a worktree of this repo can
# have such a name too (D:\Repos\DiffusionNexus-707), and a build in there is not the stable one.
# The root's backslash is trimmed on both sides: a root can be a whole drive, D:\.
function Test-VersionedInstallPath {
    param([string]$Path, [string]$InstallRoot)
    $folder = [System.IO.Path]::GetDirectoryName((Resolve-RealPath $Path))
    if ("$([System.IO.Path]::GetDirectoryName($folder))".TrimEnd('\') -ine (Resolve-RealPath $InstallRoot).TrimEnd('\')) { return $false }
    return (Test-VersionFolderName ([System.IO.Path]::GetFileName($folder))) -and (Test-OurInstall $folder)
}

# DiffusionNexus processes started from this install folder. With -AnyVersion, every one started from
# a versioned folder under the root or through the current link - "the stable build". A Debug build
# from the repo is never among them, nor the old single exe that sits directly in the root.
function Get-AppProcess {
    param([string]$InstallDir, [switch]$AnyVersion, [string]$InstallRoot = $DefaultInstallRoot)
    $all = @(Get-CimInstance Win32_Process -Filter "Name = '$AppExeName'" -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath })
    # Windows reports the exe path the way the process was started - through an 8.3 name, a
    # junction, a subst drive - so real paths are compared, never the spelling.
    if ($AnyVersion) {
        # Exactly our folders: the current link itself, or a versioned folder directly under the
        # real root. Not a neighbour whose name happens to start the same way. A real folder of the
        # link's name is not our link: with a root such as D:\Repos it is a clone of this repo, and
        # the Debug build running from it is not the stable one.
        $current = Get-CurrentLinkPath $InstallRoot
        $isLink  = (Get-DirectoryLinkTarget $current) -or -not (Test-Path -LiteralPath $current)
        return @($all | Where-Object {
            ($isLink -and (Test-PathUnder $_.ExecutablePath $current)) -or (Test-VersionedInstallPath $_.ExecutablePath $InstallRoot)
        })
    }
    $exePath = [System.IO.Path]::Combine((Resolve-FullPath $InstallDir), $AppExeName)
    return @($all | Where-Object { Test-SamePath $_.ExecutablePath $exePath })
}

# From the repo, wherever the script was started: dotnet takes the SDK version from the global.json of the
# folder it runs in. Check $LASTEXITCODE afterwards.
function Invoke-Dotnet {
    param([string[]]$Arguments)
    $ErrorActionPreference = 'Continue'   # this function's own: Windows PowerShell makes an error of redirected stderr
    Push-Location -LiteralPath $RepoRoot
    try { & dotnet @Arguments }
    finally { Pop-Location }
}

# git with this script's error handling switched off for the call. Windows PowerShell 5.1, which the .cmd
# wrapper falls back to, turns a native command's stderr into an error record, and under
# $ErrorActionPreference = 'Stop' that ends the script with a stack trace. -Quiet drops stderr; without
# it the user sees git's own message. Check $LASTEXITCODE afterwards.
function Invoke-Git {
    param([string[]]$Arguments, [switch]$Quiet)
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        if ($Quiet) { & git -C $RepoRoot @Arguments 2>$null }
        else        { & git -C $RepoRoot @Arguments }
    }
    finally { $ErrorActionPreference = $previous }
}

# The short commit of HEAD, or '' when git is missing or this is no checkout.
function Get-HeadCommit {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { return '' }
    $commit = "$(Invoke-Git @('rev-parse', '--short', 'HEAD') -Quiet)".Trim()
    if ($LASTEXITCODE -ne 0) { return '' }
    return $commit
}

function Get-ShortcutPath { return Join-Path ([Environment]::GetFolderPath('Programs')) $ShortcutName }

# The exe the Start Menu entry opens right now, or '' without an entry. Asked before the entry is
# written: it tells which stable root this PC's last build went to.
function Get-ShortcutTarget {
    $linkPath = Get-ShortcutPath
    if (-not (Test-Path -LiteralPath $linkPath)) { return '' }
    try { return "$((New-Object -ComObject WScript.Shell).CreateShortcut($linkPath).TargetPath)" }
    catch { return '' }
}

# True when the Start Menu entry opens the app through this folder, the current link as a rule. The
# folder's own name is compared and only the root above it by where it really is: an entry that names
# the version folder itself opens the same exe today and the old one after the next build.
function Test-ShortcutOpens {
    param([string]$StartDir)
    $target = Get-ShortcutTarget
    if (-not $target) { return $false }
    $folder = [System.IO.Path]::GetDirectoryName($target)
    $root   = if ($folder) { [System.IO.Path]::GetDirectoryName($folder) }
    if (-not $root) { return $false }
    return ([System.IO.Path]::GetFileName($target) -ieq $AppExeName) -and
        ([System.IO.Path]::GetFileName($folder) -ieq [System.IO.Path]::GetFileName($StartDir)) -and
        (Test-SamePath $root ([System.IO.Path]::GetDirectoryName($StartDir)))
}

# Writes the entry and says so. A failure is a warning: the build is installed and current by then, the
# rest of what there is to say must still be said, and the next run writes the entry
# (Repair-StableInstall). Returns $true when it is written.
function Set-StartMenuShortcut {
    param([string]$InstallDir)
    try { $linkPath = Write-StartMenuShortcut $InstallDir }
    catch {
        Write-Warn "the Start Menu entry could not be written - $($_.Exception.Message)"
        Write-Note "the build itself is installed. Run this again to write only the entry:  .\Scripts\build.cmd"
        return $false
    }
    Write-Ok "Start Menu shortcut at $linkPath"
    Write-Note "right-click it in the Start Menu and choose 'Pin to taskbar'"
    return $true
}

# A Start Menu entry the user can pin to the taskbar with a right-click. Pinning itself
# cannot be scripted on Windows 11.
function Write-StartMenuShortcut {
    param([string]$InstallDir)
    $linkPath = Get-ShortcutPath
    $shell    = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($linkPath)
    $shortcut.TargetPath       = Join-Path $InstallDir $AppExeName
    $shortcut.WorkingDirectory = $InstallDir
    $shortcut.IconLocation     = (Join-Path $InstallDir $AppExeName) + ',0'
    $shortcut.Description      = 'Diffusion Nexus'
    $shortcut.Save()
    return $linkPath
}

# Deletes the link itself and never what it points at. Remove-Item -Recurse on a junction
# has historically walked into the target and deleted the real files.
function Remove-DirectoryLink {
    param([string]$Path)
    [System.IO.Directory]::Delete($Path, $false)
}

# Where a directory link points, or $null for a real folder or nothing at all.
function Get-DirectoryLinkTarget {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($item -and $item.PSObject.Properties['Target'] -and @($item.Target)[0]) { return @($item.Target)[0] }
    return $null
}

# The parsed install marker of a folder, or $null when there is none, it cannot be read, or it is
# another app's.
function Read-InstallMarker {
    param([string]$InstallDir)
    $path = [System.IO.Path]::Combine($InstallDir, $InstallMarkerName)
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try { $marker = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
    catch { return $null }
    if ($null -eq $marker -or $marker.app -ne $AppName) { return $null }
    return $marker
}

# True only for a folder a previous build.ps1 published into. Everything destructive in these
# scripts is gated on this, so a folder we did not create is never cleaned. With -OneOff, only a
# one-off build's folder - a second line behind the path check, since a stable release is never a
# one-off's folder.
function Test-OurInstall {
    param([string]$InstallDir, [switch]$OneOff)
    $marker = Read-InstallMarker $InstallDir
    if ($null -eq $marker) { return $false }
    return (-not $OneOff) -or ("$($marker.version)" -match '-oneoff\.')
}

# True for a finished build. A stable folder is marked complete only once it has been made current;
# a one-off folder once its publish succeeded. Only a real true counts: a hand-edited "false" is
# not finished.
function Test-InstallComplete {
    param([string]$InstallDir)
    $marker = Read-InstallMarker $InstallDir
    return ($null -ne $marker) -and ($marker.complete -eq $true)
}

# True when the current link beside this folder points at it - the folder the Start Menu opens.
function Test-InstallCurrent {
    param([string]$InstallDir)
    $target = Get-DirectoryLinkTarget (Get-CurrentLinkPath (Split-Path -Parent $InstallDir))
    if (-not $target) { return $false }
    return (Test-SamePath $target $InstallDir)
}

# True for a version that is installed: its program is there, and it was made current. The marker says
# so, or the link itself, for a run that died between moving the link and marking the folder. The
# program is asked for because the link outlives a folder deleted by hand: without it, a version that
# is gone was refused as "already published" until develop got a new commit.
function Test-StableInstalled {
    param([string]$InstallDir)
    if (-not (Test-Path -LiteralPath ([System.IO.Path]::Combine($InstallDir, $AppExeName)) -PathType Leaf)) { return $false }
    return (Test-InstallComplete $InstallDir) -or (Test-InstallCurrent $InstallDir)
}

# Takes the current link away when it points at this folder and the version is not installed there any
# more. It opens nothing as it is, and left in place it would make a rebuild that stops half-way count
# as installed. Returns $true when there was one.
function Remove-DeadCurrentLink {
    param([string]$InstallDir)
    if (-not (Test-InstallCurrent $InstallDir) -or (Test-StableInstalled $InstallDir)) { return $false }
    Remove-DirectoryLink (Get-CurrentLinkPath (Split-Path -Parent $InstallDir))
    return $true
}

# Puts back what can be missing from an installed version. The same commit gives the same number, so
# without this a missing link or entry would have to wait for a new commit.
#  - The current link, when there is none or it leads to a version that was deleted by hand. A link that
#    leads to another version stays: somebody went back to that one.
#  - The version's outputs link, when it is gone, or when the shared folder it leads to is.
# A link that leads out of this root never gets here (Assert-RootInPlace).
#  - The Start Menu entry, when there is none (a failed write, a -NoShortcut) or it opens anything but
#    this root's current link: the stable folder was changed and changed back.
# Says what it did. Returns $true when something was missing.
function Repair-StableInstall {
    param([string]$InstallRoot, [string]$InstallDir, [string]$DataDir, [switch]$NoShortcut)
    $repaired = $false
    # Test-Path is true for a junction whose target is gone, so the target is asked as well.
    $outputs = Join-Path $InstallDir $OutputsName
    $leadsTo = Get-DirectoryLinkTarget $outputs
    if (-not (Test-Path -LiteralPath $outputs) -or ($leadsTo -and -not (Test-Path -LiteralPath $leadsTo))) {
        Set-OutputsLink -InstallDir $InstallDir -DataDir $DataDir
        Write-Ok "$outputs led nowhere and leads to $(Join-Path $DataDir $OutputsName) again"
        $repaired = $true
    }
    $linkPath = Get-CurrentLinkPath $InstallRoot
    $leadsTo  = Get-DirectoryLinkTarget $linkPath
    if (-not (Test-Path -LiteralPath $linkPath) -or ($leadsTo -and -not (Test-Path -LiteralPath $leadsTo))) {
        [void](Set-CurrentLink -InstallRoot $InstallRoot -Target $InstallDir)
        Write-Ok "$linkPath led nowhere and opens $InstallDir again"
        $repaired = $true
    }
    if (-not $NoShortcut -and -not (Test-ShortcutOpens $linkPath)) {
        $opened = Get-ShortcutTarget
        Write-Note $(if ($opened) { "the Start Menu entry opened $opened" } else { "there was no Start Menu entry" })
        [void](Set-StartMenuShortcut $linkPath)
        $repaired = $true
    }
    return $repaired
}

# The folders of the versions in a stable root, by their name and our marker.
function Get-VersionFolder {
    param([string]$InstallRoot)
    Get-ChildItem -LiteralPath $InstallRoot -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { (Test-VersionFolderName $_.Name) -and (Test-OurInstall $_.FullName) } | ForEach-Object { $_.FullName }
}

# Every mappings.xml in the version folders of these roots that is not what this shared file holds.
function Get-OtherMappings {
    param([string[]]$InstallRoot, [string]$DataDir)
    $shared = Join-Path $DataDir $MappingsName
    foreach ($root in $InstallRoot) {
        foreach ($folder in @(Get-VersionFolder $root)) {
            $own = Join-Path $folder $MappingsName
            if (-not (Test-Path -LiteralPath $own -PathType Leaf)) { continue }
            if ((Test-Path -LiteralPath $shared -PathType Leaf) -and (Test-SameContent $own $shared)) { continue }
            Get-Item -LiteralPath $own
        }
    }
}

# One line per mappings.xml, newest first: the date says which one was saved last.
function Format-MappingsList {
    param($File)
    $File | Sort-Object LastWriteTime -Descending | ForEach-Object { "  $($_.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))  $($_.FullName)" }
}

# Every different mappings.xml of these stable roots, in a version folder or shared, newest first. Of those
# with the same content only the newest. Two hard links of one file can have two dates: the folder entry of the
# one that was not written through is brought up to date later.
function Get-DistinctMappings {
    param([string[]]$InstallRoot)
    $files = foreach ($root in $InstallRoot) {
        foreach ($folder in @(Get-VersionFolder $root) + (Get-DataDir $root)) {
            $path = [System.IO.Path]::Combine($folder, $MappingsName)
            if (Test-Path -LiteralPath $path -PathType Leaf) { Get-Item -LiteralPath $path }
        }
    }
    $kept = @()
    foreach ($file in @($files | Sort-Object LastWriteTime -Descending)) {
        if (@($kept | Where-Object { Test-SameContent $_.FullName $file.FullName }).Count -eq 0) { $kept += $file }
    }
    return $kept
}

# What going on with $To would leave behind in $From: one line for the files $To does not have, and one for
# those it has with another content, a .favorites.json say. Both are outputs folders.
function Get-UnsharedOutputs {
    param([string]$From, [string]$To)
    if (-not (Test-Path -LiteralPath $From -PathType Container)) { return }
    $missing = 0
    $other   = 0
    # Not Get-ChildItem: it writes an 8.3 name in $From out long, and the rest of the path is cut off by length.
    foreach ($path in [System.IO.Directory]::GetFiles($From, '*', 'AllDirectories')) {
        $file  = New-Object System.IO.FileInfo $path
        $there = New-Object System.IO.FileInfo ([System.IO.Path]::Combine($To, $path.Substring($From.Length).TrimStart('\')))
        if (-not $there.Exists) { $missing++ }
        elseif ($file.Length -ne $there.Length -or
            ($file.LastWriteTimeUtc -ne $there.LastWriteTimeUtc -and -not (Test-SameContent $file.FullName $there.FullName))) { $other++ }
    }
    if ($missing -gt 0) { "  $missing file(s) of $From are not in $To." }
    if ($other -gt 0)   { "  $other file(s) of $From are in $To under the same name with another content. Do not copy those over." }
}

# A stable folder that was moved or copied by hand is refused before anything is built or put right. Its
# links keep the path they were made with: the current link, and the outputs link of every version. The app
# would go on saving images and mappings in the old place, or nowhere, while a build starts new ones here,
# and no later build could tell which are the user's. A link to something in this root is fine, also to
# something that is gone.
# Which of the two places has the user's files cannot be told from the links: a build at the old place after
# the move makes them lead somewhere again. So both are looked through, and what either way would leave
# behind is said before the ways.
function Assert-RootInPlace {
    param([string]$InstallRoot)
    $linkPath = Get-CurrentLinkPath $InstallRoot
    $outside  = @(@($linkPath) + @(Get-VersionFolder $InstallRoot | ForEach-Object { Join-Path $_ $OutputsName }) | Where-Object {
            $target = Get-DirectoryLinkTarget $_
            $target -and -not (Test-PathUnder $target $InstallRoot)
        })
    if ($outside.Count -eq 0) { return }

    # <old root>\<version>, or <old root>\DiffusionNexus-data\outputs.
    $link    = $outside[0]
    $leadsTo = Get-DirectoryLinkTarget $link
    $oldRoot = [System.IO.Path]::GetDirectoryName($leadsTo.TrimEnd('\'))
    if ($link -ne $linkPath) { $oldRoot = [System.IO.Path]::GetDirectoryName($oldRoot) }
    if (-not $oldRoot) { $oldRoot = $leadsTo }

    # One version from another root, and the Start Menu opens one that belongs here.
    $current = Get-DirectoryLinkTarget $linkPath
    $folder  = Split-Path -Parent $link
    if ($outside.Count -eq 1 -and $link -ne $linkPath -and $current -and -not (Test-SamePath $current $folder)) {
        Fail "The version folder $folder was moved or copied here by hand: $link leads to $leadsTo." @(
            "Nothing was built and nothing was changed. The other versions here are in order.",
            "Move that folder back to $oldRoot, or to any place outside $InstallRoot, then run the build again."
        )
    }

    $here     = [System.IO.Path]::Combine((Get-DataDir $InstallRoot), $OutputsName)
    $there    = [System.IO.Path]::Combine((Get-DataDir $oldRoot), $OutputsName)
    $alive    = Test-Path -LiteralPath $leadsTo
    $oldThere = $alive -or (Test-Path -LiteralPath (Get-DataDir $oldRoot)) -or @(Get-VersionFolder $oldRoot).Count -gt 0
    $source   = if ($alive) { $oldRoot } else { $InstallRoot }
    $dataDir  = Get-DataDir $source
    $shared   = Test-Path -LiteralPath ([System.IO.Path]::Combine($dataDir, $MappingsName)) -PathType Leaf
    $mappings = @(Get-DistinctMappings $InstallRoot, $oldRoot)
    $choose   = $mappings.Count -gt 1 -or ($mappings.Count -eq 1 -and -not $shared)

    $hints  = @("Nothing was built and nothing was changed. A build here would split your images and mappings between two places.")
    $unseen = @()
    if ($oldThere) { $unseen += @(Get-UnsharedOutputs $here $there) }
    if (-not $alive) { $unseen += @(Get-UnsharedOutputs $there $here) }
    if ($unseen.Count -gt 0) {
        $hints += "Not all of your images are in both folders:"
        $hints += $unseen
        $hints += "Whichever way you take, copy the missing ones to $AppName-data\$OutputsName of the folder you go on with, and keep both folders until you have."
    }
    if ($choose) {
        $hints += "These custom mappings of LoRA sort are not the same. The newest are the ones saved last:"
        $hints += @(Format-MappingsList $mappings)
    }

    if ($oldThere) { $hints += "$oldRoot is still there. To go on with it, set the stable folder back to it:" }
    else           { $hints += "To go on as before, move this folder back to $oldRoot and set the stable folder to it:" }
    $hints += @(
        "  in CodeSwitchX under Settings > Yard, or with",
        "  [Environment]::SetEnvironmentVariable('$InstallRootVariable', '$($oldRoot.Replace("'", "''"))', 'User')"
    )
    if ($oldThere -and $choose) { $hints += "  If it does not have the newest mappings, copy them to $([System.IO.Path]::Combine((Get-CurrentLinkPath $oldRoot), $MappingsName))." }

    $hints += @(
        "Or start in a new place and take your images and mappings along:",
        "  1. Set the stable folder to an empty folder, in the same way.",
        "  2. Copy $dataDir into it."
    )
    $step = 3
    if ($choose) {
        $hints += "  $step. Copy the newest mappings to $AppName-data\$MappingsName in the new folder."
        $step++
    }
    elseif ($shared) {
        $lastUsed = Join-Path $source ([System.IO.Path]::GetFileName("$(Get-DirectoryLinkTarget (Get-CurrentLinkPath $source))".TrimEnd('\')))
        if ((Test-OurInstall $lastUsed) -and -not (Test-Path -LiteralPath (Join-Path $lastUsed $MappingsName))) {
            $hints += "  $step. Delete $MappingsName from that copy if you deleted your custom mappings: $lastUsed has none."
            $step++
        }
    }
    $hints += "  $step. Run the build again."
    Fail "The stable folder $InstallRoot was moved or copied by hand: $link leads to $leadsTo." $hints
}

# A copy of the stable folder can turn an outputs link into a folder: the images saved through it stay in
# that version. The version the Start Menu opens, and the one this build would call installed, are refused.
function Assert-OutputsLinked {
    param([string]$InstallRoot, [string]$InstallDir, [string]$DataDir)
    foreach ($folder in @((Get-DirectoryLinkTarget (Get-CurrentLinkPath $InstallRoot)), $InstallDir) | Where-Object { $_ }) {
        $outputs = Join-Path $folder $OutputsName
        if (-not (Test-StableInstalled $folder) -or -not (Test-Path -LiteralPath $outputs) -or (Get-DirectoryLinkTarget $outputs)) { continue }
        $count = @(Get-ChildItem -LiteralPath $outputs -Recurse -File -Force -ErrorAction SilentlyContinue).Count
        $hints = if ($count -gt 0) {
            @("It holds $count file(s). A copy of the stable folder turns the link into a folder, and images saved since may be only there.",
            "Move what is not yet in $(Join-Path $DataDir $OutputsName) there, delete the folder, then run the build again.")
        }
        else { @("It holds no files. Delete it, then run the build again.") }
        Fail "$outputs is a folder, not the link to your shared images." (@("Nothing was built and nothing was changed.") + $hints)
    }
}

# Older versions whose outputs is a folder with files in it. Said at the end: they stay where they are.
function Write-RealOutputs {
    param([string]$InstallRoot, [string]$DataDir)
    foreach ($folder in @(Get-VersionFolder $InstallRoot)) {
        $outputs = Join-Path $folder $OutputsName
        if ((Get-DirectoryLinkTarget $outputs) -or -not (Test-DirectoryHasContent $outputs)) { continue }
        Write-Warn "$outputs is a folder with files in it, not a link to your shared images"
        Write-Note "move what is not yet in $(Join-Path $DataDir $OutputsName) there before you delete that version"
    }
}

# What opens an installed version right now, for the refusal below. Only what was looked up is said.
function Get-OpensHint {
    param([string]$InstallDir, [string]$Version)
    $linkPath = Get-CurrentLinkPath (Split-Path -Parent $InstallDir)
    $leadsTo  = Get-DirectoryLinkTarget $linkPath
    if ($leadsTo -and (Test-SamePath $leadsTo $InstallDir)) { "$linkPath opens it." }
    elseif ($leadsTo) {
        "$linkPath opens $leadsTo, not this version, and was left that way."
        "To open $Version again, delete that link (the link only) and run the build again."
    }
    $opened = Get-ShortcutTarget
    if (-not $opened) { "There is no Start Menu entry. A build without -NoShortcut writes it." }
    elseif (-not (Test-ShortcutOpens $linkPath)) { "The Start Menu entry opens $opened. A build without -NoShortcut changes that." }
}

# A stable build never republishes over a version folder that was made current. The number comes
# from the commit count, so the same number means the same develop commit was built before - and
# its folder may be the one the Start Menu opens, perhaps with DiffusionNexus running from it.
# A folder that never became current - an interrupted publish,
# a link that could not be made - is not installed, so build.ps1 still cleans that one; unless somebody
# started DiffusionNexus from it by hand, in which case the clean would stop at the locked exe with
# half the folder gone.
function Assert-StableTargetFree {
    param([string]$InstallDir, [string]$Version)
    if (Test-StableInstalled $InstallDir) {
        $marker = Read-InstallMarker $InstallDir
        $built  = if ($marker -and $marker.commit) { " (commit $($marker.commit))" } else { '' }
        Fail "$Version is already published in $InstallDir$built." @(
            @("A finished stable folder is never republished over. Nothing was touched.") +
            @(Get-OpensHint $InstallDir $Version) +
            @("The number comes from the commits on $ReleaseBranch, so $ReleaseBranch has not moved since that build.",
            "Merge something new into it, then:  git pull; .\Scripts\build.cmd",
            "To try uncommitted or branch work, use a folder of your own:  .\Scripts\build.cmd -InstallDir $(Format-PathArgument $OneOffExample)")
        )
    }
    $running = @(Get-AppProcess $InstallDir)
    if ($running.Count -gt 0) {
        Fail "DiffusionNexus is running from $InstallDir (PID $($running[0].ProcessId))." @(
            "That folder holds a build of $Version that was never made current, and this run would rebuild it.",
            "Close that DiffusionNexus, then run the build again."
        )
    }
}

# Deletes an install folder with its marker last. The marker is what lets a later run clean the
# folder, so a delete that stops half-way - a file still held open - must not have taken it first.
# The name is compared, not the full path: Get-ChildItem writes an 8.3 name out long, so a full
# path built from C:\Users\LITTLE~1\... never matches. A link in the folder - the outputs junction
# into the shared data folder - is unlinked, never deleted recursively: that would walk into the
# user's images.
function Remove-InstallFolder {
    param([string]$InstallDir)
    foreach ($item in @(Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { $_.Name -ine $InstallMarkerName })) {
        if ($item.PSIsContainer -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-DirectoryLink $item.FullName
        }
        else {
            Remove-Item -LiteralPath $item.FullName -Recurse -Force
        }
    }
    Remove-Item -LiteralPath $InstallDir -Recurse -Force
}

function Write-InstallMarker {
    param([string]$InstallDir, [string]$Version = '', [switch]$Complete)
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    [ordered]@{
        app         = $AppName
        version     = $Version
        complete    = [bool]$Complete
        installedAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        commit      = Get-HeadCommit
        note        = 'Written by Scripts/build.ps1. Without this file the scripts refuse to clean this folder.'
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $InstallDir $InstallMarkerName) -Encoding UTF8
}

function Test-DirectoryHasContent {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    return (@(Get-ChildItem -LiteralPath $Path -Force -ErrorAction SilentlyContinue).Count -gt 0)
}

# What publish.ps1 strips from a release folder: the EF Core design-time build hosts, the ONNX
# runtime's static library stub and the debug symbols. None of them is needed to run the app.
function Remove-PublishLeftovers {
    param([string]$PublishDir)
    $removed = 0
    foreach ($name in 'BuildHost-net472', 'BuildHost-netcore', 'onnxruntime.lib') {
        $path = Join-Path $PublishDir $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force; $removed++ }
    }
    foreach ($pdb in @(Get-ChildItem -LiteralPath $PublishDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $pdb.FullName -Force
        $removed++
    }
    return $removed
}

# What every published folder is checked for.
function Write-PayloadReport {
    param([string]$PublishDir)
    $files  = @(Get-ChildItem -LiteralPath $PublishDir -Recurse -File)
    $sizeMb = ($files | Measure-Object Length -Sum).Sum / 1MB
    Write-Note ("{0:N1} MB in {1:N0} files" -f $sizeMb, $files.Count)

    # Video playback. Without it the app still starts, and only a video preview says something is
    # wrong, so it is worth a word here.
    if (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'libvlc\win-x64\libvlc.dll'))) {
        Write-Warn "libvlc\win-x64\libvlc.dll is missing - this build cannot play videos"
    }
}

# --- versioned stable builds ---------------------------------------------------------------

function Get-VersionedInstallDir {
    param([string]$InstallRoot, [string]$Version)
    return [System.IO.Path]::Combine($InstallRoot, "$AppName-$Version")
}

# The fixed path the Start Menu shortcut and any taskbar pin target: E:\StableVersion\DiffusionNexus,
# a junction build.ps1 points at the newest versioned folder, so a pin made months ago keeps opening
# the current build. [System.IO.Path]::Combine here and wherever a root is joined: Join-Path fails on
# a drive this PC does not have, and a one-off build has to work without the stable root's drive.
function Get-CurrentLinkPath {
    param([string]$InstallRoot = $DefaultInstallRoot)
    return [System.IO.Path]::Combine((Resolve-FullPath $InstallRoot), $AppName)
}

# The folder beside the versions that holds the user's outputs and mappings.xml for all of them. It is
# the root's own: with another stable root, the data of the builds before stays where it was, and
# Get-LeftBehindData finds it.
function Get-DataDir {
    param([string]$InstallRoot = $DefaultInstallRoot)
    return [System.IO.Path]::Combine((Resolve-FullPath $InstallRoot), "$AppName-data")
}

# The stable root of the version the Start Menu entry opens (<root>\DiffusionNexus\DiffusionNexus.UI.exe),
# or $null.
function Get-OpenedRoot {
    $opened = Get-ShortcutTarget
    if (-not $opened) { return $null }
    $folder = [System.IO.Path]::GetDirectoryName($opened)
    if ($folder) { return [System.IO.Path]::GetDirectoryName($folder) }
    return $null
}

# The stable roots this PC used before, as far as anything tells: the built-in one, and the one the
# Start Menu entry still opens. Only those that are there and are not $InstallRoot itself.
function Get-EarlierRoot {
    param([string]$InstallRoot)
    $found = @()
    $roots = @($BuiltInInstallRoot, (Get-OpenedRoot))
    foreach ($root in $roots) {
        if (-not $root -or -not (Test-Path -LiteralPath $root)) { continue }
        if (@(@($InstallRoot) + $found | Where-Object { Test-SamePath $_ $root }).Count -eq 0) { $found += $root }
    }
    return $found
}

# What an earlier stable root has of the user's and this one has not, so that a build can say where it
# is. Nothing is copied or moved: that is the user's to decide. Each is the path, or $null for nothing:
# Mappings is the file the builds there used last (the current version's own, as in Set-MappingsLink),
# when the new version has none. Outputs is the folder with the images, while the new one is empty.
# -Always is for the root the Start Menu opened until now, whose data the user worked with last: both are
# named also when this root has its own, except mappings that are the same. OwnMappings says which it is.
function Get-LeftBehindData {
    param([string]$EarlierRoot, [string]$InstallDir, [string]$DataDir, [switch]$Always)
    $earlierData = Get-DataDir $EarlierRoot
    $earlierLink = Get-CurrentLinkPath $EarlierRoot
    $target      = Get-DirectoryLinkTarget $earlierLink
    $asked       = if ($target -and (Test-Path -LiteralPath $target -PathType Container)) { $earlierLink } else { $earlierData }
    $mappings    = [System.IO.Path]::Combine($asked, $MappingsName)
    $outputs     = [System.IO.Path]::Combine($earlierData, $OutputsName)
    $own         = [System.IO.Path]::Combine($InstallDir, $MappingsName)
    $noMappings  = -not (Test-Path -LiteralPath $own)
    $noOutputs   = -not (Test-DirectoryHasContent ([System.IO.Path]::Combine($DataDir, $OutputsName)))
    $nameIt      = (Test-Path -LiteralPath $mappings -PathType Leaf) -and ($noMappings -or ($Always -and -not (Test-SameContent $mappings $own)))
    return [pscustomobject]@{
        Root        = $EarlierRoot
        Mappings    = $(if ($nameIt) { $mappings })
        OwnMappings = -not $noMappings
        Outputs     = $(if (($noOutputs -or $Always) -and (Test-DirectoryHasContent $outputs)) { $outputs })
    }
}

# Get-LeftBehindData for every earlier root. Asked before the Start Menu entry is written: the entry is
# what tells which root was used until now.
function Get-LeftBehind {
    param([string]$InstallRoot, [string]$InstallDir, [string]$DataDir)
    $openedRoot = Get-OpenedRoot
    foreach ($root in @(Get-EarlierRoot $InstallRoot)) {
        Get-LeftBehindData $root $InstallDir $DataDir -Always:([bool]$openedRoot -and (Test-SamePath $openedRoot $root))
    }
}

# Said at the end, where it is read. Nothing is copied: which data is the right one is the user's to say.
function Write-LeftBehind {
    param($LeftBehind, [string]$StartDir)
    foreach ($left in $LeftBehind) {
        $here = Join-Path $StartDir $MappingsName
        if ($left.Mappings -and $left.OwnMappings) {
            Write-Warn "the builds in $($left.Root) have other custom mappings of LoRA sort than this version: $($left.Mappings)"
            Write-Note "this version keeps its own. To use those instead, close DiffusionNexus and copy that file over $here"
        }
        elseif ($left.Mappings) {
            Write-Warn "this version has none of LoRA sort's custom mappings. Those of your earlier builds are still in $($left.Mappings)"
            Write-Note "to take them along, close DiffusionNexus and copy that file to $here - the next build shares it from there"
        }
        if ($left.Outputs) {
            Write-Warn "the images Diffusion Canvas saved with your earlier builds stay in $($left.Outputs)"
            Write-Note "read 'When the stable folder changes' in Scripts\README.md before you move them or delete the earlier versions"
        }
    }
}

# What every DiffusionNexus that still runs from one of our folders means for the version just made current.
# For a repair the list has to be made before the links are: afterwards the path of an app that was started
# through the link leads to this version, whatever it runs.
function Write-RunningApps {
    param($Running, [string]$InstallDir, [string]$Version)
    foreach ($proc in $Running) {
        if (Test-StartedThroughLink $proc.ExecutablePath -LeadsTo $InstallDir) {
            Write-Warn ("DiffusionNexus (PID $($proc.ProcessId)) was started through $([System.IO.Path]::GetDirectoryName($proc.ExecutablePath)), which now leads to $Version. " +
                "It keeps the old version in memory but loads files it opens later - video, workflows, dictionaries - from the new folder. Restart it soon.")
        }
        elseif ("$((Read-InstallMarker ([System.IO.Path]::GetDirectoryName($proc.ExecutablePath))).version)" -eq $Version) {
            Write-Warn "DiffusionNexus is still running from $($proc.ExecutablePath) (PID $($proc.ProcessId)) - the same version, with the images and mappings of that folder"
        }
        else {
            Write-Warn "DiffusionNexus is still running from $($proc.ExecutablePath) (PID $($proc.ProcessId)) - the old version; restart it for $Version"
        }
    }
}

# Points the fixed path at the folder just published: creates the junction, or retargets the one an
# earlier build made. A real folder of that name is left alone and reported - the shortcut then has to
# point at the versioned folder directly. Returns $true when the link now points at the target.
# A junction cannot be retargeted, only deleted and made again; when making it fails, the old one is
# put back, so the Start Menu entry and every taskbar pin still open the previous version.
function Set-CurrentLink {
    param([string]$InstallRoot, [string]$Target)
    $linkPath   = Get-CurrentLinkPath $InstallRoot
    $targetPath = (Resolve-FullPath $Target).TrimEnd('\')

    $existingTarget = $null
    if (Test-Path -LiteralPath $linkPath) {
        $existingTarget = Get-DirectoryLinkTarget $linkPath
        if (-not $existingTarget) {
            Write-Warn "$linkPath is a real folder, not a link to a version - left alone"
            return $false
        }
        if ((Resolve-FullPath $existingTarget).TrimEnd('\') -ieq $targetPath) { return $true }
        Remove-DirectoryLink $linkPath
    }

    # The old link is gone by now. When the new one cannot be made - a virus scanner, access denied -
    # the old one is put back, so the Start Menu entry and every taskbar pin still open the previous
    # version instead of nothing. The message says which of the cases it is.
    try { New-Item -ItemType Junction -Path $linkPath -Target $targetPath | Out-Null }
    catch {
        $reason = $_.Exception.Message
        if (-not $existingTarget) {
            $state = "There is no current link now."
        }
        else {
            try {
                New-Item -ItemType Junction -Path $linkPath -Target $existingTarget | Out-Null
                $state = "$linkPath still opens the previous version."
            }
            catch {
                $state = "$linkPath is gone and could not be put back ($($_.Exception.Message)), so the Start Menu entry cannot start DiffusionNexus until a build succeeds."
            }
        }
        Fail "Could not point $linkPath at $targetPath - $reason" @(
            $state,
            $(if (Test-InstallComplete $targetPath) { "$targetPath is installed; the next run of this commit puts the link back." }
              else { "$targetPath is published but not current; the next run of this commit rebuilds it." }),
            "If something holds $linkPath or $targetPath (a virus scanner, an Explorer window inside one), close it, then run the build again."
        )
    }
    return $true
}

# Points <InstallDir>\outputs at the shared outputs folder, so the images Diffusion Canvas saves
# next to the exe land in one place for every version. A junction needs no admin rights. A real
# outputs folder is refused, never merged or deleted: it holds images.
function Set-OutputsLink {
    param([string]$InstallDir, [string]$DataDir)
    $target = Join-Path $DataDir $OutputsName
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    $linkPath = Join-Path $InstallDir $OutputsName

    if (Test-Path -LiteralPath $linkPath) {
        $existing = Get-DirectoryLinkTarget $linkPath
        if (-not $existing) {
            Fail "$linkPath is a real folder, not a link to your shared outputs." @(
                "It may hold images Diffusion Canvas saved there. Nothing in it was touched.",
                "Move its images into $target, delete the empty folder, then run the build again."
            )
        }
        if (Test-SamePath $existing $target) { return }
        Remove-DirectoryLink $linkPath
    }
    try { New-Item -ItemType Junction -Path $linkPath -Target $target | Out-Null }
    catch {
        Fail "Could not make the link $linkPath to $target - $($_.Exception.Message)" @(
            "Without it, images would be saved in the version folder itself. Do not start DiffusionNexus from there before a run succeeds.",
            "If something holds $InstallDir (a virus scanner, an Explorer window inside it), close it, then run the build again."
        )
    }
}

function Test-SameContent {
    param([string]$Path, [string]$Other)
    return [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -ceq [Convert]::ToBase64String([IO.File]::ReadAllBytes($Other))
}

# Makes the content of one version's mappings.xml the shared one. Written into the existing file, not
# copied over it, so every hard link to it sees the change.
function Write-SharedMappings {
    param([string]$Source, [string]$DataDir)
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $DataDir $MappingsName), [IO.File]::ReadAllBytes($Source))
}

# Asked before a stable folder is cleaned, so that the files the app is known to keep beside its exe do not
# go with it: the images, mappings.xml and a portable database. Anything else in the folder goes. It can be a
# folder the app ran from: a version whose exe was deleted, by hand or by a virus scanner, or one that
# never became current and was started all the same. As this script leaves them, outputs is a link and
# mappings.xml a second name of the shared file, and neither is lost with the folder. A real outputs
# folder with something in it stops the build, and so does a database. A mappings.xml of the folder's own
# becomes the shared one when this is the version the Start Menu opens, as in Set-MappingsLink; else it
# stops the build too. With -AskOnly nothing is written: the same question before the build and the tests,
# so that a refusal does not cost minutes.
function Protect-UserData {
    param([string]$InstallDir, [string]$DataDir, [switch]$AskOnly)
    $database = Get-ChildItem -LiteralPath $InstallDir -Filter "$DatabaseName*" -File -Force -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($database) {
        Fail "$($database.FullName) is a database DiffusionNexus keeps beside its exe." @(
            "This build has to clean $InstallDir first, and your models and settings may be in that file. Nothing in it was touched.",
            "Move every file named $DatabaseName* out of that folder, then run the build again.",
            "DiffusionNexus uses a database beside its exe instead of the one in %LocalAppData%\DiffusionNexus\Data. To go on with yours, put it beside the new exe afterwards."
        )
    }
    $outputs = Join-Path $InstallDir $OutputsName
    if ((Test-DirectoryHasContent $outputs) -and -not (Get-DirectoryLinkTarget $outputs)) {
        Fail "$outputs is a real folder with files in it, not a link to your shared outputs." @(
            "This build has to clean $InstallDir first, and these may be images Diffusion Canvas saved. Nothing in it was touched.",
            "Move them into $(Join-Path $DataDir $OutputsName), then run the build again."
        )
    }

    $own    = Join-Path $InstallDir $MappingsName
    $shared = Join-Path $DataDir $MappingsName
    if (-not (Test-Path -LiteralPath $own -PathType Leaf)) { return }
    if ((Test-Path -LiteralPath $shared) -and (Test-SameContent $own $shared)) { return }
    if (Test-InstallCurrent $InstallDir) {
        if (-not $AskOnly) { Write-SharedMappings $own $DataDir }
        return
    }
    Fail "$own is not the one your versions share." @(
        "This build has to clean $InstallDir first, and the file may hold mappings you saved there. Nothing in it was touched.",
        "Move it out of that folder, then run the build again."
    )
}

# mappings.xml is a file, and a file link needs admin rights, so it is shared through a hard link:
# one file under two names, which the app's StreamWriter rewrites in place. What the version the
# Start Menu opened last has is the truth: if its mappings.xml is not the shared one yet - the first
# build, or the app recreated the file after "delete all mappings" - its content becomes the shared
# one. A version without the file gets none, so deleted mappings stay deleted. With no current
# version to ask - the link is gone, or its folder was deleted - the shared file is all there is.
# A one-off (-CopyOnly) is unmerged code: it gets a copy and never touches the shared file.
# Returns what happened.
function Set-MappingsLink {
    param([string]$InstallDir, [string]$DataDir, [string]$PreviousDir, [switch]$CopyOnly)
    $shared = [System.IO.Path]::Combine($DataDir, $MappingsName)
    $own    = Join-Path $InstallDir $MappingsName
    $asked  = $PreviousDir -and (Test-Path -LiteralPath $PreviousDir -PathType Container)
    $before = if ($asked) { Join-Path $PreviousDir $MappingsName } else { $shared }

    if (-not (Test-Path -LiteralPath $before -PathType Leaf)) { return 'none yet' }
    if ($CopyOnly) {
        if (Test-Path -LiteralPath $own) { return 'own copy' }
        Copy-Item -LiteralPath $before -Destination $own
        return 'one-off copy'
    }
    if (-not (Test-SamePath $before $shared)) { Write-SharedMappings $before $DataDir }

    if (Test-Path -LiteralPath $own) {
        if (Test-SamePath $own $shared) { return 'linked' }
        return 'own copy'
    }
    try {
        New-Item -ItemType HardLink -Path $own -Target $shared | Out-Null
        return 'linked'
    }
    catch {
        # Another drive than the data folder: a hard link cannot cross volumes.
        Copy-Item -LiteralPath $shared -Destination $own
        return 'copied'
    }
}

# True when the exe was started through a directory link that now leads to $LeadsTo - the Start Menu's
# E:\StableVersion\DiffusionNexus once it points at the new build. A link of the user's own that did
# not move does not count.
# Windows reports the path as it was started, and the app looks for the files beside its exe through
# that same path, so once the link moves, those files come from the version it points at.
function Test-StartedThroughLink {
    param([string]$ExecutablePath, [string]$LeadsTo)
    $target = Get-DirectoryLinkTarget ([System.IO.Path]::GetDirectoryName((Resolve-FullPath $ExecutablePath)))
    return [bool]$target -and (Test-SamePath $target $LeadsTo)
}

# Directory.Build.props is hand-written XML with comments in it, so it is read as one string and
# only the number is looked at. It is never written: the version is stamped for the build only.
function Get-PropsVersion {
    if (-not (Test-Path -LiteralPath $PropsPath)) {
        Fail "Cannot find $PropsPath." @("The version lives in its <Version> element.")
    }
    $found = [regex]::Matches([IO.File]::ReadAllText($PropsPath), '<Version>([^<]+)</Version>')
    if ($found.Count -ne 1) {
        Fail "Expected exactly one <Version> element in Directory.Build.props, found $($found.Count)."
    }
    $current = $found[0].Groups[1].Value.Trim()
    if ($current -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
        Fail "Cannot use '$current' - expected a numeric version like 0.11.0 or 0.11.0.1."
    }
    return $current
}

# Major.Minor.Build from the props, and the commit count as the fourth part. Windows keeps each part
# of a file version in 16 bits, so a count above 65535 cannot be stamped.
function Get-StableVersion {
    param([string]$Current, [int]$CommitCount)
    if ($CommitCount -gt 65535) {
        Fail "develop has $CommitCount commits, more than the 65535 a Windows file version can hold." @(
            "Raise Major.Minor.Build in Directory.Build.props through a PR, and change Get-StableVersion to count from that commit."
        )
    }
    $n = @($Current -split '\.' | ForEach-Object { [int]$_ })
    return '{0}.{1}.{2}.{3}' -f $n[0], $n[1], $n[2], $CommitCount
}

# The version the next release gets, from the last release tag and the commit subjects since it: a
# feat: anywhere raises Minor, anything else Build. Major is never raised by a commit message. The
# props number is a floor, the one way to jump (to 1.0.0, say). With no subjects since the tag there
# is nothing to release, and the version is the tag's own. With no tag yet the props number is the
# first release.
function Get-NextReleaseVersion {
    param([string]$LastTag, [string[]]$Subjects, [string]$Floor)
    $subjects = @($Subjects | Where-Object { $_ })
    $floorVersion = [version](($Floor -split '\.')[0..2] -join '.')
    if (-not $LastTag) {
        return [pscustomobject]@{ Version = "$floorVersion"; New = $true; LastTag = '' }
    }
    $last = [version]$LastTag.Substring(1)
    if ($subjects.Count -eq 0) {
        return [pscustomobject]@{ Version = "$last"; New = $false; LastTag = $LastTag }
    }
    $feature = @($subjects | Where-Object { $_ -match '^feat(\([^)]*\))?!?:' }).Count -gt 0
    $next = if ($feature) { [version]::new($last.Major, $last.Minor + 1, 0) }
            else          { [version]::new($last.Major, $last.Minor, $last.Build + 1) }
    if ($floorVersion -gt $next) { $next = $floorVersion }
    return [pscustomobject]@{ Version = "$next"; New = $true; LastTag = $LastTag }
}

# Get-NextReleaseVersion for HEAD. The last release is the highest plain vX.Y.Z tag: git lists tags by
# name, where v0.9.12 comes after v0.12.0. Release tags sit on main's merge commits, which develop
# never contains, so the subjects are what HEAD has and the tag has not (tag..HEAD), not what lies
# between them on one line of history.
function Get-ReleaseVersion {
    $tags = @(Invoke-Git @('tag', '--list', 'v*') -Quiet | Where-Object { "$_" -match '^v\d+\.\d+\.\d+$' })
    if ($LASTEXITCODE -ne 0) { Fail "git could not list the release tags." }
    $lastTag = $tags | Sort-Object { [version]"$_".Substring(1) } -Descending | Select-Object -First 1
    $subjects = @()
    if ($lastTag) {
        $subjects = @(Invoke-Git @('log', '--no-merges', '--format=%s', "$lastTag..HEAD") -Quiet)
        if ($LASTEXITCODE -ne 0) {
            Fail "git could not list the commits since $lastTag." @(
                "A shallow clone may not have that tag's commit: git fetch --unshallow --tags"
            )
        }
    }
    return Get-NextReleaseVersion -LastTag $lastTag -Subjects $subjects -Floor (Get-PropsVersion)
}

# release.yml's refusal of a squash or rebase merge into main. Either leaves HEAD with one parent and
# the PR title as its only subject, so the feat: commits are lost, and develop never contains the
# commit the tag would go on, so every later count would start from the merge before it.
function Assert-ReleaseMerge {
    $line = "$(Invoke-Git @('rev-list', '--parents', '-n', '1', 'HEAD') -Quiet)".Trim()
    if ($LASTEXITCODE -ne 0 -or -not $line) { Fail "git could not read the parents of HEAD." }
    if (@($line -split '\s+').Count -lt 3) {
        Fail "HEAD is not a merge commit, so it is not released." @(
            "A squash or rebase merge into main loses the commit subjects the version is counted from.",
            "Merge develop into main with 'Create a merge commit'; that merge is released."
        )
    }
}

# The number of commits HEAD has, or a refusal. A shallow clone counts only what it fetched, which
# would hand out a number some earlier build already had.
function Get-CommitCount {
    $shallow = "$(Invoke-Git @('rev-parse', '--is-shallow-repository') -Quiet)".Trim()
    if ($LASTEXITCODE -ne 0) { Fail "git could not tell whether this clone is shallow." }
    if ($shallow -eq 'true') {
        Fail "This clone is shallow, so its commit count is not the real one." @(
            "Fetch the whole history, then run this again:  git fetch --unshallow"
        )
    }
    $count = "$(Invoke-Git @('rev-list', '--count', 'HEAD') -Quiet)".Trim()
    if ($LASTEXITCODE -ne 0 -or $count -notmatch '^\d+$') {
        Fail "git could not count the commits of HEAD."
    }
    return [int]$count
}

# The version a one-off -InstallDir build is stamped with, so the title bar or a log line can never
# pass it off as the stable build of the same number. The 'g' in front of the hash is load-bearing:
# a short hash can be all digits with a leading zero (0123456, about 1 commit in 270), which is not a
# valid SemVer prerelease identifier, and NuGet's restore then fails with nothing but MSB4181.
# With -Dirty, '.dirty' goes on the end: two one-offs of one commit with different uncommitted edits
# are different code.
function Get-OneOffVersion {
    param([string]$Current, [string]$Commit, [switch]$Dirty)
    if (-not $Commit) { return "$Current-oneoff.nogit" }
    if ($Dirty) { return "$Current-oneoff.g$Commit.dirty" }
    return "$Current-oneoff.g$Commit"
}

# True when git reports uncommitted or untracked files. A git that cannot answer says nothing, so the
# stamp only claims what is known.
function Test-WorkingTreeDirty {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { return $false }
    $changes = @(Invoke-Git @('status', '--porcelain', '--untracked-files=normal') -Quiet)
    return ($LASTEXITCODE -eq 0) -and ($changes.Count -gt 0)
}

# Everything that has to be true before a build may go into the stable root. This refuses rather
# than asks: a yes/no here would put a "stable" build of unmerged code on disk, under a number a
# later develop commit is going to have.
function Assert-ReleaseReady {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        Fail "git is not on your PATH." @("The stable build takes its version from the commits on $ReleaseBranch, so it needs git.")
    }

    $branch = "$(Invoke-Git @('rev-parse', '--abbrev-ref', 'HEAD') -Quiet)".Trim()
    if ($LASTEXITCODE -ne 0 -or -not $branch) {
        Fail "$RepoRoot is not a git checkout."
    }
    if ($branch -ne $ReleaseBranch) {
        Fail "You are on branch '$branch', not $ReleaseBranch." @(
            "Stable builds are only made from $ReleaseBranch, so the stable folder only ever holds merged code.",
            "Merge the branch through its PR, then:  git checkout $ReleaseBranch; git pull",
            "To try this branch's build, give it a folder of its own outside $($DefaultInstallRoot):",
            "  .\Scripts\build.cmd -InstallDir $(Format-PathArgument $OneOffExample)"
        )
    }

    # Untracked files count too: the SDK compiles every *.cs it finds whether git knows it or
    # not, so a new file that was never added would go into a build stamped with a commit that
    # does not contain it. bin\ and obj\ are ignored, so they never show up here.
    # The exit code decides, not the output: a git that fails here prints nothing to stdout, and
    # nothing reads as "no changes". The switch is given because git's own setting can hide untracked
    # files.
    $dirty = @(Invoke-Git @('status', '--porcelain', '--untracked-files=normal') -Quiet)
    if ($LASTEXITCODE -ne 0) {
        Fail "git status failed (exit code $LASTEXITCODE), so the working tree could not be checked." @(
            "Run git status yourself to see why - a damaged index or a safe.directory refusal are the usual causes."
        )
    }
    if ($dirty.Count -gt 0) {
        Fail "The working tree has uncommitted or untracked files." @(
            @("A stable build has to match a commit on $ReleaseBranch. Commit, stash, ignore or delete these first:") +
            @($dirty | Select-Object -First 8 | ForEach-Object { "  $_" })
        )
    }

    # --tags: the version counts from the last release tag, and those sit on main's merge commits,
    # which develop never contains - fetching develop alone never brings them. --force: origin's tags
    # win, or a release tag re-made there stops the fetch with "would clobber existing tag".
    Write-Note "fetching origin/$ReleaseBranch and the release tags"
    Invoke-Git @('fetch', '--quiet', '--tags', '--force', 'origin', $ReleaseBranch)
    if ($LASTEXITCODE -ne 0) {
        Fail "git fetch failed." @("Check your network and GitHub login, then run this script again.")
    }

    # Both directions. Behind means the build would not be of what is on origin; ahead means it
    # would be of commits that never went through a PR, and the number it takes from the count
    # would later belong to a different commit on origin.
    $counts = "$(Invoke-Git @('rev-list', '--left-right', '--count', "HEAD...origin/$ReleaseBranch") -Quiet)".Trim()
    if ($LASTEXITCODE -ne 0 -or -not ($counts -match '^(\d+)\s+(\d+)$')) {
        Fail "Could not compare $ReleaseBranch with origin/$ReleaseBranch." @("Does the remote 'origin' have a '$ReleaseBranch' branch?")
    }
    $ahead  = [int]$Matches[1]
    $behind = [int]$Matches[2]
    if ($ahead -gt 0) {
        Fail "$ReleaseBranch is $ahead commit(s) ahead of origin/$ReleaseBranch." @(
            "A stable build is of code that is already on origin. $ReleaseBranch takes commits only through PRs.",
            "Move them to a branch and open a PR:  git branch feature/<name>; git reset --hard origin/$ReleaseBranch"
        )
    }
    if ($behind -gt 0) {
        Fail "$ReleaseBranch is $behind commit(s) behind origin/$ReleaseBranch." @("git pull, then run this script again.")
    }
    Write-Ok "on $ReleaseBranch, clean, level with origin"
}
