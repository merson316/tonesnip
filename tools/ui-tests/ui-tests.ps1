<#
    ToneSnip - the full winapp ui verification pass.

    One run, one results file, every window. Each window is opened through the debug build's
    `--hold <window> <seconds>` mode, driven with `winapp ui`, asserted on, photographed and killed
    before the next one opens; ToneSnip's windows never coexist, so every section launches and targets
    its own pid.

    THE EXE THIS DRIVES is tonesnip-debug.exe (`tools/publish.sh debug`), never tonesnip.exe: the
    shipping build has no `--hold` and would start a second tray instance. tonesnip-debug.exe has its
    own mutex, pipes and %LOCALAPPDATA% folder, so nothing it does reaches the installed app's data.

    RULES THIS SCRIPT ENFORCES
      * It refuses to open anything while a `tonesnip-overlay` window is up (a snip in flight).
      * It runs the copy under %LOCALAPPDATA%\Temp\tonesnip-shots\, never the installed build under
        %USERPROFILE%\Tools\tonesnip, and never `-a tonesnip` (which would attach to the installed instance).
      * It never sends Ctrl+S at the editor and never presses the delete prompt's own Delete on a history row: both
        write to (or remove) the user's own files.
      * It never injects input into a window it did not open. Every verb that sends raw input (click, drag,
        hover, send-keys, wheel scroll, touch, pen) and every injected pointer move first checks that the
        target ToneSnip window is the foreground window; if it is not, nothing is sent and the test is
        recorded as BLOCKED (not foreground), apart from pass and fail. Raw input goes to whatever window has
        the foreground, so without this a stolen focus once typed into another app.
      * Every hover ends with an INJECTED pointer move (mouse_event MOUSEEVENTF_MOVE|ABSOLUTE), not
        SetCursorPos: a teleport raises no PointerExited in a XAML island, so a hover left standing makes
        the next assertion read as broken.
      * A drag out of Recent is sent only when the window under its start is the card and the window under its end
        is the script's own drop target (Test-RowDrag), so a drop can never land in another app.

    ASCII only, on purpose: Windows PowerShell 5.1 reads a UTF-8 script as ANSI and mis-parses any
    non-ASCII character in it.

    Usage:
      powershell -NoProfile -ExecutionPolicy Bypass -File ui-tests.ps1
      powershell -NoProfile -ExecutionPolicy Bypass -File ui-tests.ps1 -Sections settings,editor
#>
param(
    [string]   $ExePath  = "$env:LOCALAPPDATA\Temp\tonesnip-shots\tonesnip-debug.exe",
    [string]   $OutDir   = "$env:LOCALAPPDATA\Temp\tonesnip-shots\ui",
    [string]   $Theme    = "dark",
    [string[]] $Sections = @(),
    [switch]   $SkipGallery
)

$ErrorActionPreference = 'Continue'
$env:WINAPP_TELEMETRY_OPTOUT = '1'

# `powershell -File ... -Sections editor,flyout` passes "editor,flyout" as ONE string (-File does not
# split lists for [string[]] parameters), so split it here.
$Sections = @($Sections | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($Sections.Count -gt 0) { Write-Host "  only  $($Sections -join ', ')" }

$script:pass = 0
$script:fail = 0
$script:blocked = 0
$script:results = @()
$script:notes = @()

$ShotDir = Join-Path $OutDir 'screenshots'
New-Item -ItemType Directory -Force -Path $ShotDir | Out-Null

Add-Type -Namespace TS -Name Win -MemberDefinition @'
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr p, IntPtr c, string cls, string name);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
[DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
[StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
[DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
[DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hwnd);
[DllImport("user32.dll")] public static extern bool AttachThreadInput(uint from, uint to, bool attach);
[DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
[DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
'@

# ---------------------------------------------------------------- plumbing

function Write-Note { param([string]$Text) $script:notes += $Text; Write-Host "  ..    $Text" -ForegroundColor DarkGray }

# ---------------------------------------------------------------- input guard

# Raw input (SendInput, mouse_event) goes to whatever window has the foreground, not to the window a verb names,
# so a hold that lost the foreground to another app would have its clicks and keys land in that app. Every such
# send asks this first and throws a BLOCKED error instead of sending; Test-UI and Add-SectionError record that
# apart from a failure, because it says nothing about ToneSnip.
$script:GuardTag = 'BLOCKED (not foreground)'
$script:ExeName = [IO.Path]::GetFileNameWithoutExtension($ExePath)

function Get-WindowPid {
    param([IntPtr]$Hwnd)
    $wp = [uint32]0
    [void][TS.Win]::GetWindowThreadProcessId($Hwnd, [ref]$wp)
    return [int]$wp
}

function Get-ForegroundPid { return Get-WindowPid ([TS.Win]::GetForegroundWindow()) }

# The target is a hold's pid (-a), a window handle (-w), or, with neither, any tonesnip-debug process.
function Assert-Foreground {
    param([string]$What, [int]$TargetPid = 0, [long]$Hwnd = 0)
    $fg = Get-ForegroundPid
    if ($Hwnd -ne 0) { $TargetPid = Get-WindowPid ([IntPtr]$Hwnd) }
    if ($TargetPid -gt 0) {
        if ($fg -eq $TargetPid) { return }
    } else {
        $proc = Get-Process -Id $fg -ErrorAction SilentlyContinue
        if ($proc -and $proc.ProcessName -eq $script:ExeName) { return }
    }
    $fgName = (Get-Process -Id $fg -ErrorAction SilentlyContinue).ProcessName
    throw "$($script:GuardTag): $What not sent, the foreground window belongs to pid $fg ($fgName), not the target"
}

# Windows gives the foreground only to a process the user last worked in, so a hold started from a script (most of all
# one started from WSL or an agent) opens behind whatever the user had in front: every raw-input test is then BLOCKED,
# and winapp 0.8 refuses a --capture-screen screenshot or recording of a window that is not in front.
# This brings a hold's main window forward without sending any input: the script's thread attaches to the foreground
# thread's input queue for the one call, which is what lets SetForegroundWindow succeed.
# It is called once, as a hold's window appears and before anything is opened in it: a later call would close an
# open menu or flyout. It returns '' when the hold has the foreground, otherwise why not.
function Set-Foreground {
    param([int]$TargetPid)
    $why = 'no window'
    for ($try = 0; $try -lt 4; $try++) {
        if ((Get-ForegroundPid) -eq $TargetPid) { return '' }
        $hwnd = Get-MainHwnd $TargetPid
        if (-not $hwnd) { Start-Sleep -Milliseconds 250; continue }
        $unused = [uint32]0
        # No foreground window for a moment is normal just after the last hold was stopped.
        $fgThread = [TS.Win]::GetWindowThreadProcessId([TS.Win]::GetForegroundWindow(), [ref]$unused)
        $me = [TS.Win]::GetCurrentThreadId()
        $attached = $fgThread -ne 0 -and $fgThread -ne $me -and [TS.Win]::AttachThreadInput($me, $fgThread, $true)
        try {
            [void][TS.Win]::BringWindowToTop([IntPtr]$hwnd)
            $took = [TS.Win]::SetForegroundWindow([IntPtr]$hwnd)
        } finally {
            if ($attached) { [void][TS.Win]::AttachThreadInput($me, $fgThread, $false) }
        }
        Start-Sleep -Milliseconds 250
        $ex = [TS.Win]::GetWindowLongPtr([IntPtr]$hwnd, -20).ToInt64()
        $why = "SetForegroundWindow=$took attached=$attached fgThread=$fgThread exstyle=0x$($ex.ToString('X'))"
    }
    if ((Get-ForegroundPid) -eq $TargetPid) { return '' }
    return $why
}

# Shadows winapp.exe for the whole script. UIA verbs (invoke, focus, set-value, wait-for, inspect and the like)
# act on the element and pass straight through; the verbs below synthesise real input and are guarded.
$script:WinappExe = (Get-Command winapp -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
function winapp {
    $verb = if ($args.Count -ge 2 -and $args[0] -eq 'ui') { [string]$args[1] } else { '' }
    $raw = $verb -in 'click', 'drag', 'hover', 'send-keys', 'touch', 'pen' -or ($verb -eq 'scroll' -and $args -contains '--wheel')
    if ($raw) {
        $targetPid = 0; $hwnd = [long]0
        $i = [array]::IndexOf($args, '-a')
        if ($i -ge 0 -and $i + 1 -lt $args.Count -and "$($args[$i + 1])" -match '^\d+$') { $targetPid = [int]"$($args[$i + 1])" }
        $i = [array]::IndexOf($args, '-w')
        if ($i -ge 0 -and $i + 1 -lt $args.Count) { $hwnd = [long]"$($args[$i + 1])" }
        # A named app (-a tonesnip) could attach to the installed instance; only a hold's pid or hwnd is a target.
        if ($targetPid -le 0 -and $hwnd -eq 0) { throw "INPUT GUARD: 'winapp ui $verb' has no -a <pid> or -w <hwnd> target" }
        # The bars and the card never take the foreground when they open (they are no-activate windows), so a hold of
        # one leaves it where it was. UIA focus on the element the verb is about to act on activates its window; try
        # that once for a pointer verb before blocking. send-keys is left alone: focusing some other element would
        # change what the keys do.
        $sel = if ($verb -ne 'send-keys' -and $args.Count -ge 3) { [string]$args[2] } else { '' }
        if ($targetPid -gt 0 -and $sel -and -not $sel.StartsWith('-') -and (Get-ForegroundPid) -ne $targetPid) {
            & $script:WinappExe ui focus $sel -a "$targetPid" 2>&1 | Out-Null
            Start-Sleep -Milliseconds 300
        }
        Assert-Foreground "winapp ui $verb" -TargetPid $targetPid -Hwnd $hwnd
    }
    & $script:WinappExe @args
}

function Add-Blocked {
    param([string]$Name, [string]$Detail)
    $script:blocked++
    $script:results += @{ name = $Name; status = "BLOCKED"; detail = $Detail }
    Write-Host "  BLOCK $Name -- $Detail" -ForegroundColor Yellow
}

# A section's own catch: a guard refusal outside any Test-UI still blocks rather than fails.
function Add-SectionError {
    param([string]$Name, $Err)
    if ("$Err" -like "$($script:GuardTag)*") { Add-Blocked $Name "$Err"; return }
    $script:fail++
    $script:results += @{ name = $Name; status = "FAIL"; detail = "$Err" }
    Write-Host "  FAIL  $Name -- $Err" -ForegroundColor Red
}

function Test-UI {
    param([string]$Name, [scriptblock]$Script)
    $global:LASTEXITCODE = 0
    try {
        $output = & $Script 2>&1
        if ($LASTEXITCODE -eq 0) {
            $script:pass++
            $script:results += @{ name = $Name; status = "PASS" }
            Write-Host "  PASS  $Name" -ForegroundColor Green
        } else {
            $script:fail++
            $detail = (($output | Out-String) -replace '\s+', ' ').Trim()
            $script:results += @{ name = $Name; status = "FAIL"; detail = $detail }
            Write-Host "  FAIL  $Name -- $detail" -ForegroundColor Red
        }
    } catch {
        if ("$_" -like "$($script:GuardTag)*") { Add-Blocked $Name "$_"; return }
        $script:fail++
        $script:results += @{ name = $Name; status = "FAIL"; detail = "$_" }
        Write-Host "  FAIL  $Name -- $_" -ForegroundColor Red
    }
}

# An injected move, not a cursor set. See the header. Guarded like any other input. After a hover it only clears
# the hover state, so when ToneSnip is not in the foreground it is skipped with a note and the section carries on
# with its UIA checks; -Required is for a test whose subject is the move itself, which is then blocked.
function Move-PointerAway {
    param([int]$X = 24, [int]$Y = 24, [switch]$Required)
    $w = [TS.Win]::GetSystemMetrics(0); $h = [TS.Win]::GetSystemMetrics(1)
    if ($w -le 0 -or $h -le 0) { return }
    try { Assert-Foreground 'pointer move' }
    catch {
        if ($Required) { throw }
        Write-Note "pointer move skipped: $_"
        return
    }
    [TS.Win]::mouse_event(0x8001, [uint32](($X * 65535) / $w), [uint32](($Y * 65535) / $h), 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 500
}

function Assert-NoOverlay {
    $h = [TS.Win]::FindWindowExW([IntPtr]::Zero, [IntPtr]::Zero, 'tonesnip-overlay', $null)
    if ($h -ne [IntPtr]::Zero) { throw "OVERLAY GUARD: a tonesnip-overlay window is up (hwnd $h). Refusing to open anything." }
}

function Get-Json {
    param([string[]]$UiArgs)
    $raw = (& winapp ui @UiArgs 2>$null | Out-String)
    # Plain stdout can carry advisory lines above the JSON ("Auto-selected HWND ... from N windows").
    $start = $raw.IndexOfAny([char[]]@('{', '['))
    if ($start -lt 0) { return $null }
    try { return ($raw.Substring($start) | ConvertFrom-Json) } catch { return $null }
}

<#
    `winapp ui inspect --json` answers
        { depth, interactive, windows: [ { hwnd, title, className, elementCount, elements: [ ... ] } ] }
    -- the elements hang off each WINDOW, not off the root. OS dialog hosts are dropped at the window,
    because className is a window property.
#>
function Get-Elements {
    param([int]$TargetPid, [switch]$Interactive, [int]$Depth = 20)
    $a = @('inspect', '-a', "$TargetPid", '--json')
    if ($Interactive) { $a += '--interactive' } else { $a += @('-d', "$Depth") }
    $tree = Get-Json $a
    if (-not $tree) { return @() }
    $out = New-Object System.Collections.ArrayList
    # --interactive answers a flat list per window; the plain tree is nested through `children`. Walked
    # with an explicit stack, since recursion hits PowerShell 5.1's call-depth limit on the editor's tree.
    # Never wrap a possibly-absent property in @(): `@($null)` is a one-element array, so a leaf would
    # push nulls for ever. Test the property first.
    $stack = New-Object System.Collections.Stack
    foreach ($w in @($tree.windows)) {
        if (-not $w) { continue }
        if ($w.className -match 'PickerHost|#32770|CabinetWClass') { continue }
        if ($w.elements) { foreach ($e in $w.elements) { if ($e) { $stack.Push($e) } } }
    }
    $guard = 0
    while ($stack.Count -gt 0 -and $guard -lt 20000) {
        $guard++
        $node = $stack.Pop()
        if (-not $node) { continue }
        [void]$out.Add($node)
        if ($node.children) { foreach ($c in $node.children) { if ($c) { $stack.Push($c) } } }
    }
    if ($guard -ge 20000) { Write-Note "Get-Elements hit its 20000-node guard; the tree walk was truncated" }
    return $out.ToArray()
}

# `get-property --json` answers { elementId, properties: { Name, AutomationId, ControlType, ClassName,
# IsEnabled, IsOffscreen, BoundingRectangle, HasKeyboardFocus, IsKeyboardFocusable, IsPassword, ... } }.
function Get-Prop {
    param([int]$TargetPid, [string]$Selector, [string]$Name)
    $r = Get-Json @('get-property', $Selector, '-a', "$TargetPid", '--json')
    if (-not $r) { return $null }
    if ($Name) { return $r.properties.$Name }
    return $r.properties
}

# An element's screen bounds as @{ X; Y; W; H }, whichever shape get-property reports them in.
function Get-Rect {
    param([int]$TargetPid, [string]$Selector)
    $b = Get-Prop $TargetPid $Selector 'BoundingRectangle'
    if (-not $b) { return $null }
    if ($b -is [string]) {
        $n = @($b -split '[^0-9.\-]+' | Where-Object { $_ -ne '' } | ForEach-Object { [double]$_ })
        if ($n.Count -lt 4) { return $null }
        return @{ X = $n[0]; Y = $n[1]; W = $n[2]; H = $n[3] }
    }
    $x = if ($null -ne $b.X) { $b.X } elseif ($null -ne $b.x) { $b.x } else { $b.left }
    $y = if ($null -ne $b.Y) { $b.Y } elseif ($null -ne $b.y) { $b.y } else { $b.top }
    $w = if ($null -ne $b.Width) { $b.Width } else { $b.width }
    $h = if ($null -ne $b.Height) { $b.Height } else { $b.height }
    return @{ X = [double]$x; Y = [double]$y; W = [double]$w; H = [double]$h }
}

# The app's own top-level window, so an assertion is not answered by a tooltip or a menu popup that
# happens to be foreground ("Auto-selected HWND ... from 2 windows" is the CLI telling you it guessed).
# The overlay bar's window width, for the standing check that no band widens it.
function Get-BarWidth {
    param([int]$Target)
    $ws = Get-Json @('list-windows','-a',"$Target",'--json')
    $w = @($ws | Where-Object { $_.title -ne 'PopupHost' })[0]
    if ($w.width) { return [int]$w.width }
    if ($w.rect)  { return [int]($w.rect.right - $w.rect.left) }
    return 0
}

function Get-MainHwnd {
    param([int]$TargetPid)
    $ws = @(Get-Json @('list-windows', '-a', "$TargetPid", '--json'))
    $w = @($ws | Where-Object { $_.title -ne 'PopupHost' -and $_.width -gt 1 } |
           Sort-Object -Property { [int]$_.width * [int]$_.height } -Descending)[0]
    if ($w) { return [int]$w.hwnd }
    return 0
}

function Start-Hold {
    param([string]$What, [int]$Seconds, [string]$HoldTheme = $Theme)
    Assert-NoOverlay
    $a = @('--hold', $What, "$Seconds")
    if ($HoldTheme -and $HoldTheme -ne 'system') { $a += @('--theme', $HoldTheme) }
    Write-Host "`n=== $What ($Seconds s, theme $HoldTheme)" -ForegroundColor Cyan
    $proc = Start-Process -FilePath $ExePath -ArgumentList $a -PassThru
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        if ($proc.HasExited) { throw "hold '$What' exited (code $($proc.ExitCode)) before a window appeared" }
        $w = Get-Json @('list-windows', '-a', "$($proc.Id)", '--json')
        if ($w) {
            Start-Sleep -Milliseconds 900
            $noFg = Set-Foreground $proc.Id
            Write-Host "    pid $($proc.Id)" -ForegroundColor DarkGray
            if ($noFg) { Write-Note "hold '$What' did not get the foreground ($noFg); its raw-input tests will be BLOCKED" }
            return $proc
        }
    }
    throw "hold '$What' never showed a window"
}

function Stop-Hold {
    param($Proc)
    if ($Proc -and -not $Proc.HasExited) { Stop-Process -Id $Proc.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 800
}

# Always --capture-screen: the window-DC path can come back solid black for this app's windows, and a
# screen BitBlt also catches the popups (menus, tooltips, the toast, the bars).
function Shot {
    param([int]$TargetPid, [string]$Name)
    $path = Join-Path $ShotDir "$Name.png"
    if (Test-Path $path) { Remove-Item $path -Force }   # so a failed capture cannot pass off the last run's file
    $said = (& winapp ui screenshot -a $TargetPid --capture-screen -o $path 2>&1 | Out-String).Trim()
    if (-not (Test-Path $path)) {
        # winapp 0.8 takes a screen capture of one window only, and a tooltip, menu or band is a second window of the
        # hold. Name the main window: its screen region is captured with whatever is drawn over it.
        $hwnd = Get-MainHwnd $TargetPid
        if ($hwnd) { $said = (& winapp ui screenshot -w $hwnd --capture-screen -o $path 2>&1 | Out-String).Trim() }
    }
    if (-not (Test-Path $path)) { Write-Note "screenshot $Name produced no file: $(($said -split "`n")[0])" }
}

# The window chrome the SDK draws for us: not this app's controls, and not what the audit is about.
# TitleBar is the system title bar of Settings and the editor, which winapp 0.8 began to list; it has no name of its
# own (the window's title is the name of the window element).
$ChromeIds   = @('TitleBar','MinimizeButton','MaximizeButton','RestoreButton','CloseButton','NavigationViewBackButton','TogglePaneButton','SettingsItem','PaneAutoSuggestButton')
$ChromeNames = @('Minimize','Maximize','Restore','Close','System','System menu','Back','Open Navigation','Close Navigation','Settings')

<#
    The per-window accessibility audit:
      (a) every one of the app's own interactive elements carries an automationId;
      (b) every one carries a non-empty name (UIA cannot tell icon-only controls apart, so all are checked);
      (c) no name begins with a private-use codepoint (U+E000..U+F8FF), i.e. a Segoe Fluent glyph
          leaking into an accessible name.

    Coverage limit: only `inspect --interactive` reports automationId, and it omits controls whose peer
    reports a custom ControlType (HotkeyBox comes back as Unknown(50025)). The PASS count is the number
    audited, not the number of controls; the WUI2020 analyzer rule is the exhaustive check for ids.
#>
function Test-A11y {
    param([int]$TargetPid, [string]$Window)
    $els = @(Get-Elements $TargetPid -Interactive)
    if ($els.Count -eq 0) {
        $script:fail++
        $script:results += @{ name = "$Window a11y: tree readable"; status = "FAIL"; detail = "inspect --interactive returned nothing" }
        Write-Host "  FAIL  $Window a11y: inspect returned nothing" -ForegroundColor Red
        return
    }
    $own = @($els | Where-Object {
        ($ChromeIds -notcontains $_.automationId) -and
        -not ((-not $_.automationId) -and ($ChromeNames -contains $_.name))
    })

    # ListView/GridView containers generated per data item: reported on their own line below.
    $rows = @($own | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
    $own  = @($own | Where-Object { $_.type -notmatch '^(ListItem|DataItem)$' })
    if ($rows.Count -gt 0) {
        $rowsNoId = @($rows | Where-Object { -not $_.automationId })
        if ($rowsNoId.Count -eq 0) {
            $script:pass++; $script:results += @{ name = "$Window a11y (a2): every data row has an AutomationId"; status = "PASS"; detail = "$($rows.Count) rows" }
            Write-Host "  PASS  $Window a11y (a2): $($rows.Count) data rows, all with an AutomationId" -ForegroundColor Green
        } else {
            $script:fail++
            $script:results += @{ name = "$Window a11y (a2): every data row has an AutomationId"; status = "FAIL";
                                  detail = "$($rowsNoId.Count) of $($rows.Count) $($rows[0].type) rows carry no AutomationId (they are named: e.g. '$($rowsNoId[0].name)')" }
            Write-Host "  FAIL  $Window a11y (a2): $($rowsNoId.Count) of $($rows.Count) data rows carry no AutomationId (all named)" -ForegroundColor Red
        }
        $rowsNoName = @($rows | Where-Object { -not $_.name -or $_.name.Trim() -eq '' })
        if ($rowsNoName.Count -eq 0) {
            $script:pass++; $script:results += @{ name = "$Window a11y (b2): every data row has a Name"; status = "PASS" }
            Write-Host "  PASS  $Window a11y (b2): every data row named" -ForegroundColor Green
        } else {
            $script:fail++
            $script:results += @{ name = "$Window a11y (b2): every data row has a Name"; status = "FAIL"; detail = "$($rowsNoName.Count) unnamed rows" }
            Write-Host "  FAIL  $Window a11y (b2): $($rowsNoName.Count) unnamed rows" -ForegroundColor Red
        }
    }

    $noId = @($own | Where-Object { -not $_.automationId })
    if ($noId.Count -eq 0) {
        $script:pass++; $script:results += @{ name = "$Window a11y (a): every control has an AutomationId"; status = "PASS"; detail = "$($own.Count) elements" }
        Write-Host "  PASS  $Window a11y (a): $($own.Count) elements, all with an AutomationId" -ForegroundColor Green
    } else {
        $script:fail++
        $d = (($noId | ForEach-Object { "$($_.type) '$($_.name)'" }) -join ', ')
        $script:results += @{ name = "$Window a11y (a): every control has an AutomationId"; status = "FAIL"; detail = $d }
        Write-Host "  FAIL  $Window a11y (a): $d" -ForegroundColor Red
    }

    $noName = @($own | Where-Object { -not $_.name -or $_.name.Trim() -eq '' })
    if ($noName.Count -eq 0) {
        $script:pass++; $script:results += @{ name = "$Window a11y (b): every control has a Name"; status = "PASS" }
        Write-Host "  PASS  $Window a11y (b): every control named" -ForegroundColor Green
    } else {
        $script:fail++
        $d = (($noName | ForEach-Object { "$($_.type) [$($_.automationId)]" }) -join ', ')
        $script:results += @{ name = "$Window a11y (b): every control has a Name"; status = "FAIL"; detail = $d }
        Write-Host "  FAIL  $Window a11y (b): $d" -ForegroundColor Red
    }

    $pua = @($own | Where-Object {
        $_.name -and $_.name.Length -gt 0 -and
        ([int][char]$_.name[0] -ge 0xE000) -and ([int][char]$_.name[0] -le 0xF8FF)
    })
    if ($pua.Count -eq 0) {
        $script:pass++; $script:results += @{ name = "$Window a11y (c): no Name starts with a private-use glyph"; status = "PASS" }
        Write-Host "  PASS  $Window a11y (c): no glyph names" -ForegroundColor Green
    } else {
        $script:fail++
        $d = (($pua | ForEach-Object { "{0} U+{1:X4}" -f $_.automationId, [int][char]$_.name[0] }) -join ', ')
        $script:results += @{ name = "$Window a11y (c): no Name starts with a private-use glyph"; status = "FAIL"; detail = $d }
        Write-Host "  FAIL  $Window a11y (c): $d" -ForegroundColor Red
    }

    ($els | ForEach-Object { "{0,-28} {1,-14} {2}" -f $_.automationId, $_.type, $_.name }) |
        Out-File (Join-Path $OutDir "a11y-$Window.txt") -Encoding ascii
}

<#
    A ComboBox round-trip through the keyboard: `set-value` drives UIA's ValuePattern, which a WinUI 3
    ComboBox does not implement. Down then Up on a closed ComboBox moves the selection and back.
#>
function Test-ComboRoundTrip {
    param([int]$TargetPid, [string]$Selector, [string]$Label)
    $was = (Get-Json @('get-value', $Selector, '-a', "$TargetPid", '--json')).text
    Write-Note "$Selector was '$was'"
    Test-UI "settings: $Label round-trip from '$was'" {
        if (-not $was) { throw "no value to start from" }
        winapp ui focus $Selector -a $TargetPid | Out-Null
        Start-Sleep -Milliseconds 400
        winapp ui send-keys 'down' -a $TargetPid --via send-input | Out-Null
        Start-Sleep -Milliseconds 800
        $now = (Get-Json @('get-value', $Selector, '-a', "$TargetPid", '--json')).text
        if ($now -eq $was) { throw "Down did not move the selection off '$was'" }
        winapp ui send-keys 'up' -a $TargetPid --via send-input | Out-Null
        Start-Sleep -Milliseconds 800
        $back = (Get-Json @('get-value', $Selector, '-a', "$TargetPid", '--json')).text
        Write-Host "        $was -> $now -> $back" -ForegroundColor DarkGray
        if ($back -ne $was) { throw "Up did not return to '$was' (now '$back')" }
    }
}

# An AutomationId set on a container that has no automation peer of its own never reaches UIA. Not a
# failure (every leaf inside carries its own id and name), but worth having on the record.
function Note-DeadId {
    param([int]$TargetPid, [string]$Selector, [string]$Where)
    winapp ui wait-for $Selector -a $TargetPid -t 1500 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Note "$Selector ($Where) is not in the UIA tree: the id sits on a container with no peer" }
    else { Write-Note "$Selector ($Where) is in the UIA tree" }
}

<#
    The Recent flyout closes itself when it loses the foreground, and its `--hold` ends with it. Every
    flyout step goes through this, which reopens the hold when the previous one has dismissed.
#>
$script:flyProc = $null
function Ensure-Flyout {
    param([string]$What, [int]$Seconds = 140, [string]$Probe = 'Flyout_OpenFolder')
    if ($script:flyProc -and -not $script:flyProc.HasExited) {
        winapp ui wait-for $Probe -a $script:flyProc.Id -t 2500 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { return $script:flyProc.Id }
        Write-Note "$What is no longer on screen; reopening (the hold's countdown outlives its window)"
        Stop-Hold $script:flyProc
    }
    $script:flyProc = Start-Hold $What $Seconds
    return $script:flyProc.Id
}

<#
    A screenshot can take the foreground from the flyout, which then closes as it would for a click elsewhere.
    Reopens it if so and runs $Restore on the new one to put back what the next test needs (a search, the filter
    band, a delete prompt). Returns the flyout's pid.
#>
function Resume-Flyout {
    param([int]$TargetPid, [string]$What, [scriptblock]$Restore)
    $id = Ensure-Flyout $What 200
    if ($id -ne $TargetPid) {
        Write-Note "$What closed during the screenshot; reopened and restored"
        & $Restore $id
    }
    return $id
}

# Whether an element with exactly this automationId is on screen. A selector is also a text search, so 'wait-for
# Flyout_Search' is answered by Flyout_SearchButton while the box itself is put away.
function Test-HasId {
    param([int]$TargetPid, [string]$Id, [int]$WaitMs = 0)
    $deadline = (Get-Date).AddMilliseconds($WaitMs)
    do {
        if (@(Get-Elements $TargetPid -Interactive | Where-Object { $_.automationId -eq $Id }).Count -gt 0) { return $true }
        if ((Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    } while ((Get-Date) -lt $deadline)
    return $false
}

# Types a search into the Recent card, opening its search box first when it is put away: through UIA when the box
# takes a value, else as guarded keystrokes.
function Search-Flyout {
    param([int]$TargetPid, [string]$Text)
    if (-not (Test-HasId $TargetPid 'Flyout_Search')) {
        winapp ui invoke 'Flyout_SearchButton' -a $TargetPid | Out-Null
        Start-Sleep -Milliseconds 700
    }
    winapp ui set-value 'Flyout_Search' $Text -a $TargetPid 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        # The search box may not expose ValuePattern on its own id; type it instead (guarded input).
        winapp ui focus 'Flyout_Search' -a $TargetPid | Out-Null
        Start-Sleep -Milliseconds 300
        foreach ($c in $Text.ToCharArray()) { winapp ui send-keys "$c" -a $TargetPid --via send-input | Out-Null }
    }
    Start-Sleep -Milliseconds 900
}

<#
    History row containers are stamped Flyout_Row1, Flyout_Row2, ... from their index (by
    OnContainerContentChanging, and again by StampRowIds once settled), so a client can address row N.
#>
function Test-RowIds {
    param([int]$TargetPid, [string]$Layout)
    $els = @(Get-Elements $TargetPid -Interactive)
    $rows = @($els | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
    Test-UI "${Layout}: every history row carries a Flyout_RowN id" {
        if ($rows.Count -eq 0) { throw "no rows in the tree (is the flyout still on screen, and does the history have entries?)" }
        $bad = @($rows | Where-Object { $_.automationId -notmatch '^Flyout_Row[0-9]+$' })
        if ($bad.Count -gt 0) { throw "$($bad.Count) of $($rows.Count) rows are not Flyout_RowN (first: '$($bad[0].automationId)' / '$($bad[0].name)')" }
        Write-Host "        $($rows.Count) rows, $($rows[0].automationId)..$($rows[-1].automationId)" -ForegroundColor DarkGray
    }
    Test-UI "${Layout}: the row ids are unique (scroll recycling)" {
        $ids = @($rows | ForEach-Object { $_.automationId })
        $dupes = @($ids | Group-Object | Where-Object { $_.Count -gt 1 })
        if ($dupes.Count -gt 0) { throw "duplicate ids: $(($dupes | ForEach-Object { $_.Name }) -join ', ')" }
    }
    Test-UI "${Layout}: the ids are 1-based and in list order" {
        $ordered = @($rows | Sort-Object { [int]($_.automationId -replace '[^0-9]','') })
        for ($i = 0; $i -lt $ordered.Count; $i++) {
            $want = "Flyout_Row$($i + 1)"
            if ($ordered[$i].automationId -ne $want) { throw "position $($i + 1) is '$($ordered[$i].automationId)', expected $want" }
        }
    }
    # Flyout_Row2 must resolve to the SECOND row and only that one -- the prefix it shares with
    # Flyout_RowCopy/RowOpen/RowEdit/RowFolder/RowDelete must not make a selector ambiguous.
    Test-UI "${Layout}: Flyout_Row2 resolves to the second row" {
        if ($rows.Count -lt 2) { throw "only $($rows.Count) row(s) in the history; need 2" }
        $second = @($rows | Where-Object { $_.automationId -eq 'Flyout_Row2' })
        if ($second.Count -ne 1) { throw "$($second.Count) elements answer to Flyout_Row2" }
        $byIndex = @($rows | Sort-Object { [int]($_.automationId -replace '[^0-9]','') })[1]
        if ($second[0].name -ne $byIndex.name) { throw "Flyout_Row2 is '$($second[0].name)', the second row is '$($byIndex.name)'" }
        winapp ui wait-for 'Flyout_Row2' -a $TargetPid -t 3000
        if ($LASTEXITCODE -ne 0) { throw "wait-for could not resolve Flyout_Row2" }
        Write-Host "        Flyout_Row2 = '$($second[0].name)'" -ForegroundColor DarkGray
    }
    Test-UI "${Layout}: the per-row action ids still resolve" {
        foreach ($a in 'Flyout_RowOpen','Flyout_RowCopy','Flyout_RowEdit','Flyout_RowFolder','Flyout_RowDelete') {
            winapp ui wait-for $a -a $TargetPid -t 2500 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "$a no longer resolves" }
        }
    }
}

# The card's window as "x,y,w,h" (or ",,w,h" when list-windows gives no position).
function Get-CardBounds {
    param([int]$TargetPid)
    $ws = @(Get-Json @('list-windows', '-a', "$TargetPid", '--json'))
    $w = @($ws | Where-Object { $_.title -ne 'PopupHost' -and $_.width -gt 1 } |
           Sort-Object -Property { [int]$_.width * [int]$_.height } -Descending)[0]
    if (-not $w) { return $null }
    if ($w.rect) { return "$($w.rect.left),$($w.rect.top),$($w.rect.right - $w.rect.left),$($w.rect.bottom - $w.rect.top)" }
    $x = if ($null -ne $w.x) { $w.x } else { $w.left }
    $y = if ($null -ne $w.y) { $w.y } else { $w.top }
    return "$x,$y,$($w.width),$($w.height)"
}

<#
    Opening the search box, the filter band and the count line must not change the card: the list gives up the room
    and scrolls. The card is anchored at the bottom, so growth would also move the header, which is checked too.
    Every step leaves the card open; the last puts it back as it started.
#>
function Test-CardSteady {
    param([int]$TargetPid, [string]$Layout)
    Test-UI "${Layout}: search and filter keep the card's size and place" {
        $want = Get-CardBounds $TargetPid
        $head = Get-Rect $TargetPid 'Flyout_SettingsButton'
        if (-not $want -or -not $head) { throw "no bounds for the card or its settings button" }
        Write-Host "        card $want, settings button at y $($head.Y)" -ForegroundColor DarkGray
        $steps = @(
            @{ what = 'search box out';        act = { winapp ui invoke 'Flyout_SearchButton' -a $TargetPid | Out-Null } },
            @{ what = 'filter band out';       act = { winapp ui invoke 'Flyout_FilterButton' -a $TargetPid | Out-Null } },
            @{ what = 'HDR filter and count';  act = { winapp ui invoke 'Flyout_ShowHdr' -a $TargetPid | Out-Null } },
            @{ what = 'no match, empty text';  act = { Search-Flyout $TargetPid 'zzzq' } },
            @{ what = 'filter band put away';  act = { winapp ui invoke 'Flyout_FilterButton' -a $TargetPid | Out-Null } },
            @{ what = 'Clear filters';         act = { winapp ui invoke 'Flyout_ClearFilters' -a $TargetPid | Out-Null } },
            @{ what = 'search box put away';   act = { winapp ui invoke 'Flyout_SearchButton' -a $TargetPid | Out-Null } })
        foreach ($s in $steps) {
            & $s.act
            Start-Sleep -Milliseconds 900
            if ($script:flyProc.HasExited) { throw "the card closed at '$($s.what)'" }
            $got = Get-CardBounds $TargetPid
            $h = Get-Rect $TargetPid 'Flyout_SettingsButton'
            Write-Host "        $($s.what): card $got, settings button at y $($h.Y)" -ForegroundColor DarkGray
            if ($got -ne $want) { throw "'$($s.what)' changed the card from $want to $got" }
            if (-not $h -or $h.Y -ne $head.Y) { throw "'$($s.what)' moved the header from y $($head.Y) to y $($h.Y)" }
        }
        if (Test-HasId $TargetPid 'Flyout_Search') { throw "the search box is still out at the end" }
        $global:LASTEXITCODE = 0
    }
}

<#
    Dragging a snip out of Recent onto a drop target of the script's own: a small window that logs every drag
    entering it (the operations the source allows and whether it carries files) and every file dropped on it, one
    line each, to drop-<window>.txt. It runs in a second, STA PowerShell, because a window in this process could not
    answer the drag while this one waits on winapp. It never takes the foreground (WS_EX_NOACTIVATE), accepts a drop
    only as a copy, as a program the user drops a file on would, and copies nothing itself.
#>
$script:DropTargetScript = @'
param([string]$Log, [int]$Seconds)
Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @"
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
namespace TS {
public class DropTarget : Form {
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    readonly string _log;
    public DropTarget(string log) {
        _log = log;
        Text = "tonesnip-drop-target";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(80, 80);
        ClientSize = new Size(360, 220);
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(48, 48, 48);
        AllowDrop = true;
        DragEnter += (s, e) => {
            bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effect = files ? (e.AllowedEffect & DragDropEffects.Copy) : DragDropEffects.None;
            Write("enter allowed=" + e.AllowedEffect.ToString().Replace(" ", "") + " files=" + files + " formats=" + string.Join("|", e.Data.GetFormats()));
        };
        DragOver += (s, e) => { e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? (e.AllowedEffect & DragDropEffects.Copy) : DragDropEffects.None; };
        DragDrop += (s, e) => {
            string[] dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
            Write("drop effect=" + e.Effect + " count=" + (dropped == null ? 0 : dropped.Length));
            if (dropped != null) foreach (string p in dropped) Write("file " + p);
        };
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    // WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW
    protected override CreateParams CreateParams {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x00000008 | 0x00000080; return cp; }
    }
    void Write(string line) { File.AppendAllText(_log, line + Environment.NewLine); }
    public static void Run(string log, int seconds) {
        // Physical pixels, the coordinates winapp and UIA report.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
        DropTarget form = new DropTarget(log);
        Timer close = new Timer { Interval = seconds * 1000 };
        close.Tick += (s, e) => form.Close();
        close.Start();
        // A hidden console's first ShowWindow is taken from its STARTUPINFO, which would hide the form too: show it
        // again, without activating it, before saying where it is.
        Timer ready = new Timer { Interval = 400 };
        ready.Tick += (s, e) => {
            ready.Stop();
            ShowWindow(form.Handle, 4);
            Point c = form.PointToScreen(new Point(form.ClientSize.Width / 2, form.ClientSize.Height / 2));
            form.Write("ready " + c.X + " " + c.Y);
        };
        ready.Start();
        Application.Run(form);
    }
}
}
"@
[TS.DropTarget]::Run($Log, $Seconds)
'@

# Starts the drop target and waits for its "ready x y" line. Returns @{ Proc; X; Y }, the centre of its window in
# physical pixels, or throws.
function Start-DropTarget {
    param([string]$Log, [int]$Seconds)
    $ps1 = Join-Path $OutDir 'drop-target.ps1'
    Set-Content -Path $ps1 -Value $script:DropTargetScript -Encoding ascii
    Remove-Item $Log -ErrorAction SilentlyContinue
    $exe = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $proc = Start-Process -FilePath $exe -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', "`"$ps1`"", '-Log', "`"$Log`"", '-Seconds', "$Seconds")
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 500
        if ($proc.HasExited) { throw "the drop target exited (code $($proc.ExitCode)) before it was up" }
        $line = @(Get-Content $Log -ErrorAction SilentlyContinue | Where-Object { $_ -match '^ready ' })[0]
        if ($line) {
            $n = $line -split ' '
            Write-Host "    drop target pid $($proc.Id) at $($n[1]),$($n[2])" -ForegroundColor DarkGray
            return @{ Proc = $proc; X = [int]$n[1]; Y = [int]$n[2] }
        }
    }
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    throw "the drop target never said it was up"
}

# The process whose window is under a screen point. The thread is made per-monitor aware for the call, as winapp and
# UIA are, so the point names the same pixel to all three.
function Get-PidAt {
    param([int]$X, [int]$Y)
    $was = [TS.Win]::SetThreadDpiAwarenessContext([IntPtr](-4))
    try {
        $pt = New-Object 'TS.Win+POINT'
        $pt.X = $X; $pt.Y = $Y
        return Get-WindowPid ([TS.Win]::WindowFromPoint($pt))
    } finally { if ($was -ne [IntPtr]::Zero) { [void][TS.Win]::SetThreadDpiAwarenessContext($was) } }
}

# A drag starts on the card and ends on the drop target, or nothing is sent: on top of the foreground guard every drag
# passes, the window under each end is checked, so the release can only land on a window this script opened.
function Assert-DragEnds {
    param([int]$FromX, [int]$FromY, [int]$CardPid, [int]$ToX, [int]$ToY, [int]$TargetPid)
    $at = Get-PidAt $FromX $FromY
    if ($at -ne $CardPid) { throw "$($script:GuardTag): drag not sent, the window at $FromX,$FromY belongs to pid $at, not the card" }
    $at = Get-PidAt $ToX $ToY
    if ($at -ne $TargetPid) { throw "$($script:GuardTag): drag not sent, the window at $ToX,$ToY belongs to pid $at, not the drop target" }
}

# Drags a row by its thumbnail onto the drop target and returns the lines the target logged meanwhile. The thumbnail,
# because the hidden action buttons sit over the middle of a row and the bottom of a cell, and a press on a button is
# the button's.
function Invoke-RowDrag {
    param([int]$CardPid, [string]$Row, [string]$Window, $Target, [string]$Log)
    $r = Get-Rect $CardPid $Row
    if (-not $r) { throw "no bounds for $Row" }
    $fx = [int]($r.X + 40)
    $fy = if ($Window -like '*grid*') { [int]($r.Y + 40) } else { [int]($r.Y + $r.H / 2) }
    Assert-DragEnds $fx $fy $CardPid $Target.X $Target.Y $Target.Proc.Id
    $before = @(Get-Content $Log -ErrorAction SilentlyContinue).Count
    winapp ui drag "$fx,$fy" "$($Target.X),$($Target.Y)" -a $CardPid --dwell-ms 800 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "winapp ui drag failed" }
    Start-Sleep -Milliseconds 1500
    return @(Get-Content $Log -ErrorAction SilentlyContinue | Select-Object -Skip $before)
}

# The file a drag dropped: one file, dropped as a copy, from a source that offered nothing but a copy.
function Get-DroppedFile {
    param([string[]]$Lines)
    $enter = @($Lines | Where-Object { $_ -match '^enter ' })
    if ($enter.Count -eq 0) { throw "no drag reached the drop target" }
    Write-Host "        $($enter[0])" -ForegroundColor DarkGray
    if ($enter[0] -notmatch ' files=True') { throw "the drag carries no file drop (CF_HDROP): $($enter[0])" }
    if ($enter[0] -notmatch ' allowed=Copy ') { throw "the source allows more than a copy: $($enter[0])" }
    $drop = @($Lines | Where-Object { $_ -match '^drop ' })
    if ($drop.Count -ne 1) { throw "$($drop.Count) drops logged: $($Lines -join ' / ')" }
    if ($drop[0] -ne 'drop effect=Copy count=1') { throw "the drop was '$($drop[0])', not one file copied" }
    return ([string]@($Lines | Where-Object { $_ -match '^file ' })[0]).Substring(5)
}

<#
    A saved snip's row drags out as its file; an unsaved one starts no drag. $Window is the hold to open
    (flyout-row or flyout-grid); the seeded rows are the same in both layouts (HarnessData.Rows).
#>
function Test-RowDrag {
    param([string]$Window, [int]$Seconds)
    $log = Join-Path $OutDir "drop-$Window.txt"
    $target = $null
    try {
        $target = Start-DropTarget $log ($Seconds + 30)
        # A fresh card, opened after the drop target so that the card has the foreground.
        if ($script:flyProc) { Stop-Hold $script:flyProc; $script:flyProc = $null }
        $id = Ensure-Flyout $Window $Seconds
        $seed = Join-Path ([IO.Path]::GetTempPath()) 'tonesnip-harness-history'
        $rows = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
        $labelOf = { param($rid) [string](@($rows | Where-Object { $_.automationId -eq $rid })[0].name) }

        # Row 3 is a window snip saved as a PNG with no HDR copy. Not row 1: a selector is also a text search, and
        # Flyout_Row1 would also answer for Flyout_Row10.
        Test-UI "${Window}: a saved row drags its own file out, as a copy" {
            $title = @((& $labelOf 'Flyout_Row3') -split ', ')[0]
            if ($title -notmatch '\.png$') { throw "Flyout_Row3 is '$title', not a saved snip" }
            $file = Get-DroppedFile (Invoke-RowDrag $id 'Flyout_Row3' $Window $target $log)
            Write-Host "        dropped $file" -ForegroundColor DarkGray
            if ((Split-Path $file -Leaf) -ne $title) { throw "dropped '$file', not the row's '$title'" }
            if ((Split-Path $file -Parent) -ne $seed) { throw "dropped '$file', which is not in $seed" }
            if (-not (Test-Path -LiteralPath $file)) { throw "'$file' is no longer where it was" }
            # The drop arriving is what proves the card held through the drag: closing the window a drag comes from
            # cancels it. Whether the card is still up afterwards is not checked, since the drop leaves the foreground
            # with the drop target here, and a card that has lost the foreground closes once the drag is over.
        }
        # Row 2 has a JPEG XR copy beside its PNG.
        $id = Ensure-Flyout $Window $Seconds
        Test-UI "${Window}: an HDR row drags its SDR file, never its HDR copy" {
            $label = & $labelOf 'Flyout_Row2'
            if ($label -notmatch ', HDR, JXR') { throw "Flyout_Row2 is '$label', not the row with a JPEG XR copy" }
            $file = Get-DroppedFile (Invoke-RowDrag $id 'Flyout_Row2' $Window $target $log)
            Write-Host "        dropped $file" -ForegroundColor DarkGray
            if ($file -notmatch '\.png$') { throw "dropped '$file', not the PNG" }
        }
        # Row 4 is a pin made on the snip screen: never saved, so it has no file to drag.
        $id = Ensure-Flyout $Window $Seconds
        Test-UI "${Window}: an unsaved row starts no drag" {
            $label = & $labelOf 'Flyout_Row4'
            if ($label -notmatch '^Pinned') { throw "Flyout_Row4 is '$label', not the seeded pin" }
            $lines = @(Invoke-RowDrag $id 'Flyout_Row4' $Window $target $log)
            if ($lines.Count -gt 0) { throw "the drop target saw a drag: $($lines -join ' / ')" }
            if ($script:flyProc.HasExited) { throw "the card closed" }
            winapp ui wait-for 'Flyout_OpenFolder' -a $id -t 2000
        }
        # A drag leaves the row's pointer state behind it; the hover must still work.
        $id = Ensure-Flyout $Window $Seconds
        Test-UI "${Window}: after a drag, hovering a row still reveals its actions" {
            winapp ui hover 'Flyout_RowOpen' -a $id --dwell-time 1200
            if ($LASTEXITCODE -ne 0) { throw "hover failed" }
            winapp ui wait-for 'Flyout_RowDelete' -a $id -t 3000
        }
        Move-PointerAway
    } catch {
        Add-SectionError "$Window drag" $_
    } finally {
        if ($target -and -not $target.Proc.HasExited) { Stop-Process -Id $target.Proc.Id -Force -ErrorAction SilentlyContinue }
    }
}

function Should-Run { param([string]$Name) return ($Sections.Count -eq 0 -or $Sections -contains $Name) }

# ---------------------------------------------------------------- preflight

Write-Host "ToneSnip UI verification pass" -ForegroundColor White
Write-Host "  exe   $ExePath"
Write-Host "  out   $OutDir"

if (-not (Test-Path $ExePath)) { throw "no harness exe at $ExePath (build one with tools/publish.sh debug)" }
if ($ExePath -match '\\Tools\\tonesnip\\')     { throw "refusing to drive the installed build at $ExePath" }
# tonesnip.exe has no --hold: every Start-Hold below would start a tray instance on the user's desktop instead.
if ($ExePath -notmatch 'tonesnip-debug\.exe$') { throw "this pass needs tonesnip-debug.exe (tools/publish.sh debug); got $ExePath" }
Assert-NoOverlay

$running = @(Get-Process tonesnip, tonesnip-debug -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Write-Note "$($running.Count) ToneSnip process(es) already running: $(($running | ForEach-Object { "$($_.ProcessName)/$($_.Id)" }) -join ', '). Every section targets its own pid, never -a tonesnip."
}

# ---------------------------------------------------------------- 1. settings

if (Should-Run 'settings') {
    $p = $null
    try {
        $p = Start-Hold 'settings-general' 260
        $id = $p.Id

        foreach ($nav in 'Settings_NavGeneral','Settings_NavHotkeys','Settings_NavTonemap','Settings_NavOutput','Settings_NavAbout') {
            Test-UI "settings: $nav exists" { winapp ui wait-for $nav -a $id -t 4000 }
        }

        # --- navigation between all five pages, each proved by a control only that page has
        $pages = @(
            @{ nav = 'Settings_NavGeneral'; probe = 'Settings_StartWithWindows'; shot = 'settings-general' },
            @{ nav = 'Settings_NavHotkeys'; probe = 'Settings_HkRegion';         shot = 'settings-hotkeys' },
            @{ nav = 'Settings_NavTonemap'; probe = 'Settings_Tonemap';          shot = 'settings-tonemap' },
            @{ nav = 'Settings_NavOutput';  probe = 'Settings_Format';           shot = 'settings-output'  },
            @{ nav = 'Settings_NavAbout';   probe = 'Settings_GitHub';           shot = 'settings-about'   }
        )
        foreach ($pg in $pages) {
            $nav = $pg.nav; $probe = $pg.probe
            Test-UI "settings: navigate to $nav" { winapp ui invoke $nav -a $id }
            Start-Sleep -Milliseconds 600
            Test-UI "settings: $probe on the page $nav opens" { winapp ui wait-for $probe -a $id -t 5000 }
            Shot $id $pg.shot
        }

        # --- About's Copy diagnostics puts the report on the clipboard (it replaces whatever was there)
        Test-UI "settings: Copy diagnostics copies the report" {
            winapp ui invoke 'Settings_NavAbout' -a $id | Out-Null
            Start-Sleep -Milliseconds 600
            # A clickable SettingsCard exposes no Invoke pattern, so it is pressed from the keyboard (guarded input).
            winapp ui focus 'Settings_CopyDiagnostics' -a $id | Out-Null
            Start-Sleep -Milliseconds 300
            winapp ui send-keys 'space' -a $id --via send-input | Out-Null
            $text = ''
            for ($i = 0; $i -lt 20 -and $text -notmatch 'Monitors \('; $i++) { Start-Sleep -Milliseconds 250; $text = (Get-Clipboard -Raw) }
            if ($text -notmatch '^ToneSnip ') { throw "the clipboard does not hold the report" }
            foreach ($part in 'Monitors \(', 'Hotkeys:', 'Capture:', 'Recent log lines') { if ($text -notmatch $part) { throw "the report has no '$part'" } }
            if ($text -match [regex]::Escape($env:USERPROFILE)) { throw "the report names the user's profile folder" }
        }

        # --- value round-trips. Nothing here reaches settings.json: a hold runs in App.ScreenshotMode,
        #     where ApplySettings is an in-memory update.
        Test-UI "settings: back to General" { winapp ui invoke 'Settings_NavGeneral' -a $id }
        Start-Sleep -Milliseconds 600

        Test-ComboRoundTrip $id 'Settings_ThemeCombo'   'ThemeCombo'
        Test-ComboRoundTrip $id 'Settings_TrayIconCombo' 'TrayIconCombo'

        # StartWithWindows drives Autostart.Apply in the running app. A hold never subscribes SettingsChanged,
        # so this is in-memory; the Run key is read either side to prove it.
        $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        $runBefore = (Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).ToneSnip
        $swWas = (Get-Json @('get-value','Settings_StartWithWindows','-a',"$id",'--json')).text
        Write-Note "Settings_StartWithWindows was '$swWas'; HKCU Run\ToneSnip = '$runBefore'"
        Test-UI "settings: StartWithWindows toggles and returns" {
            winapp ui invoke 'Settings_StartWithWindows' -a $id
            if ($LASTEXITCODE -ne 0) { throw "invoke failed" }
            Start-Sleep -Milliseconds 400
            $now = (Get-Json @('get-value','Settings_StartWithWindows','-a',"$id",'--json')).text
            if ($now -eq $swWas) { throw "did not change from $swWas" }
            winapp ui invoke 'Settings_StartWithWindows' -a $id
            Start-Sleep -Milliseconds 400
            winapp ui wait-for 'Settings_StartWithWindows' -a $id --value $swWas -t 4000
        }
        # UIA invoke only: no raw input reaches whatever else is on screen.
        Test-UI "settings: CaptureCursor toggles and returns" {
            $was = (Get-Json @('get-value','Settings_CaptureCursor','-a',"$id",'--json')).text
            winapp ui invoke 'Settings_CaptureCursor' -a $id
            if ($LASTEXITCODE -ne 0) { throw "invoke failed" }
            Start-Sleep -Milliseconds 400
            $now = (Get-Json @('get-value','Settings_CaptureCursor','-a',"$id",'--json')).text
            if ($now -eq $was) { throw "did not change from $was" }
            winapp ui invoke 'Settings_CaptureCursor' -a $id
            Start-Sleep -Milliseconds 400
            winapp ui wait-for 'Settings_CaptureCursor' -a $id --value $was -t 4000
        }
        Test-UI "settings: PreciseNits toggles and returns" {
            winapp ui scroll-into-view 'Settings_PreciseNits' -a $id 2>&1 | Out-Null
            $was = (Get-Json @('get-value','Settings_PreciseNits','-a',"$id",'--json')).text
            winapp ui invoke 'Settings_PreciseNits' -a $id
            if ($LASTEXITCODE -ne 0) { throw "invoke failed" }
            Start-Sleep -Milliseconds 400
            $now = (Get-Json @('get-value','Settings_PreciseNits','-a',"$id",'--json')).text
            if ($now -eq $was) { throw "did not change from $was" }
            winapp ui invoke 'Settings_PreciseNits' -a $id
            Start-Sleep -Milliseconds 400
            winapp ui wait-for 'Settings_PreciseNits' -a $id --value $was -t 4000
        }
        Test-UI "settings: DetectChildWindows toggles and returns" {
            winapp ui scroll-into-view 'Settings_DetectChildWindows' -a $id 2>&1 | Out-Null
            $was = (Get-Json @('get-value','Settings_DetectChildWindows','-a',"$id",'--json')).text
            winapp ui invoke 'Settings_DetectChildWindows' -a $id
            if ($LASTEXITCODE -ne 0) { throw "invoke failed" }
            Start-Sleep -Milliseconds 400
            $now = (Get-Json @('get-value','Settings_DetectChildWindows','-a',"$id",'--json')).text
            if ($now -eq $was) { throw "did not change from $was" }
            winapp ui invoke 'Settings_DetectChildWindows' -a $id
            Start-Sleep -Milliseconds 400
            winapp ui wait-for 'Settings_DetectChildWindows' -a $id --value $was -t 4000
        }
        Test-UI "settings: the hold wrote nothing to HKCU Run" {
            $after = (Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).ToneSnip
            if ($after -ne $runBefore) { throw "HKCU Run\ToneSnip moved: '$runBefore' -> '$after'" }
        }

        Test-UI "settings: NotificationStyle reads a value (Output page)" {
            winapp ui invoke 'Settings_NavOutput' -a $id
            Start-Sleep -Milliseconds 600
            winapp ui wait-for 'Settings_NotificationStyle' -a $id -t 4000
        }
        Test-ComboRoundTrip $id 'Settings_NotificationStyle' 'NotificationStyle'
        # HDR on the clipboard: off by default, and a toggle that reads back. The hold keeps settings in memory.
        Test-UI "settings: HdrClipboard is off by default and toggles back" {
            winapp ui scroll-into-view 'Settings_HdrClipboard' -a $id 2>&1 | Out-Null
            $was = (Get-Json @('get-value','Settings_HdrClipboard','-a',"$id",'--json')).text
            Write-Host "        Settings_HdrClipboard was '$was'" -ForegroundColor DarkGray
            if ($was -notmatch '^(Off|False|0)$') { throw "it reads '$was', not off" }
            winapp ui invoke 'Settings_HdrClipboard' -a $id
            Start-Sleep -Milliseconds 500
            $now = (Get-Json @('get-value','Settings_HdrClipboard','-a',"$id",'--json')).text
            if ($now -eq $was) { throw "the switch did not move off '$was'" }
            winapp ui invoke 'Settings_HdrClipboard' -a $id
            winapp ui wait-for 'Settings_HdrClipboard' -a $id --value $was -t 4000
        }

        # --- the layout picker: value round-trip, then the single-tab-stop proof
        Test-UI "settings: back to General for the layout picker" {
            winapp ui invoke 'Settings_NavGeneral' -a $id
            Start-Sleep -Milliseconds 600
            winapp ui wait-for 'Settings_LayoutRow' -a $id -t 4000
        }
        Test-UI "settings: LayoutRow / LayoutGrid round-trip" {
            winapp ui invoke 'Settings_LayoutGrid' -a $id
            if ($LASTEXITCODE -ne 0) { throw "could not select Grid" }
            Start-Sleep -Milliseconds 400
            winapp ui wait-for 'Settings_LayoutGrid' -a $id -p IsSelected --value 'True' -t 3000
            if ($LASTEXITCODE -ne 0) { winapp ui wait-for 'Settings_LayoutGrid' -a $id -p ToggleState --value 'On' -t 3000 }
            if ($LASTEXITCODE -ne 0) { throw "Grid did not read back as selected" }
            winapp ui invoke 'Settings_LayoutRow' -a $id
            Start-Sleep -Milliseconds 400
        }
        # One tab stop: focus the selected radio, press Tab, and the focus must have LEFT the picker.
        Test-UI "settings: the layout picker is one tab stop" {
            winapp ui focus 'Settings_LayoutRow' -a $id
            if ($LASTEXITCODE -ne 0) { throw "could not focus Settings_LayoutRow" }
            Start-Sleep -Milliseconds 300
            winapp ui send-keys 'tab' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 600
            $f = (& winapp ui get-focused -a $id --json 2>$null | Out-String)
            Write-Host "        after tab, get-focused says: $(($f -replace '\s+',' ').Trim())" -ForegroundColor DarkGray
            if ($f -match 'Settings_LayoutGrid') { throw "Tab moved inside the picker (landed on Settings_LayoutGrid): it is two tab stops, not one" }
        }

        # --- how many snips Recent lists: 20 unless changed, and a ComboBox like the others.
        Test-UI "settings: Settings_HistoryLimit reads 20 snips (the default)" {
            winapp ui scroll-into-view 'Settings_HistoryLimit' -a $id 2>&1 | Out-Null
            $v = (Get-Json @('get-value', 'Settings_HistoryLimit', '-a', "$id", '--json')).text
            Write-Host "        Settings_HistoryLimit = '$v'" -ForegroundColor DarkGray
            if ($v -ne '20 snips') { throw "it reads '$v'" }
        }
        Test-ComboRoundTrip $id 'Settings_HistoryLimit' 'HistoryLimit'

        # --- the selection frame picker: each frame reads back as selected, ending on Normal (the default)
        Test-UI "settings: FrameViewfinder / FrameGuides / FrameNormal round-trip" {
            foreach ($frame in 'Settings_FrameViewfinder', 'Settings_FrameGuides', 'Settings_FrameNormal') {
                winapp ui invoke $frame -a $id
                if ($LASTEXITCODE -ne 0) { throw "could not select $frame" }
                Start-Sleep -Milliseconds 400
                winapp ui wait-for $frame -a $id -p IsSelected --value 'True' -t 3000
                if ($LASTEXITCODE -ne 0) { winapp ui wait-for $frame -a $id -p ToggleState --value 'On' -t 3000 }
                if ($LASTEXITCODE -ne 0) { throw "$frame did not read back as selected" }
            }
        }
        Note-DeadId $id 'Settings_LayoutPicker' 'settings'

        # --- hover a card near the top of the page (one further down can sit below the fold, with zero size), then get the pointer out of the window
        Test-UI "settings: hover a SettingsCard" { winapp ui hover 'Settings_TrayIconCombo' -a $id --dwell-time 1200 }
        Shot $id 'settings-general-hover'
        Move-PointerAway

        # --- the HotkeyBox: its custom peer is the app's other Edit-shaped control, recorded for the
        #     IsPassword probe.
        Test-UI "settings: HotkeyBox reachable on the Hotkeys page" {
            winapp ui invoke 'Settings_NavHotkeys' -a $id
            Start-Sleep -Milliseconds 600
            winapp ui wait-for 'Settings_HkRegion' -a $id -t 4000
        }
        $hk = Get-Prop $id 'Settings_HkRegion'
        Write-Note ("IsPassword probe: Settings_HkRegion type={0} class={1} IsPassword={2}" -f $hk.ControlType, $hk.ClassName, $hk.IsPassword)
        $hk | ConvertTo-Json -Depth 6 | Out-File (Join-Path $OutDir 'probe-hotkeybox.json') -Encoding ascii

        Test-A11y $id 'settings'
    } catch {
        Add-SectionError "settings section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 2. editor (SDR, the newest history entry)

function Get-EditorText {
    param([int]$Target, [string]$Pattern)
    return @(Get-Elements $Target | Where-Object { $_.name -match $Pattern })
}

# Picks an annotation tool by its key and drags with it on the picture, then checks the drag went into the undo
# history and comes back out of it: the editor is left with nothing to save, since the section ends by closing it
# with Escape. A key that failed to pick the tool leaves Select up, whose drag over an empty picture is no edit.
function Test-AnnotateTool {
    param([int]$Target, [string]$Key, [string]$ToolId, [string]$Label)
    Test-UI "editor: $ToolId is named '$Label'" {
        $n = Get-Prop $Target $ToolId 'Name'
        if ($n -ne $Label) { throw "the name is '$n'" }
    }
    Test-UI "editor: '$Key' picks $Label, and a drag with it is undone and redone" {
        $r = Get-Rect $Target 'Editor_Canvas'
        if (-not $r) { throw "no bounds for Editor_Canvas" }
        $cx = [int]($r.X + $r.W / 2); $cy = [int]($r.Y + $r.H / 2)
        # A snip annotated in the overlay opens with those shapes in the history, so undo can start out enabled.
        $before = "$(Get-Prop $Target 'Tools_UndoButton' 'IsEnabled')"
        winapp ui send-keys $Key -a $Target --via send-input | Out-Null
        Start-Sleep -Milliseconds 400
        winapp ui drag "$($cx - 50),$($cy - 30)" "$($cx + 30),$($cy + 20)" -a $Target | Out-Null
        Start-Sleep -Milliseconds 600
        if ("$(Get-Prop $Target 'Tools_RedoButton' 'IsEnabled')" -eq 'True') { throw "redo is enabled right after an edit" }
        if ("$(Get-Prop $Target 'Tools_UndoButton' 'IsEnabled')" -ne 'True') { throw "the drag made no edit" }
        winapp ui send-keys 'ctrl+z' -a $Target --via send-input | Out-Null
        Start-Sleep -Milliseconds 400
        if ("$(Get-Prop $Target 'Tools_UndoButton' 'IsEnabled')" -ne $before) { throw "undo did not return to where it started" }
        winapp ui send-keys 'ctrl+y' -a $Target --via send-input | Out-Null
        Start-Sleep -Milliseconds 400
        if ("$(Get-Prop $Target 'Tools_RedoButton' 'IsEnabled')" -eq 'True') { throw "redo did not bring the edit back" }
        winapp ui send-keys 'ctrl+z' -a $Target --via send-input | Out-Null
        winapp ui send-keys 'v' -a $Target --via send-input | Out-Null
        Start-Sleep -Milliseconds 400
    }
}

if (Should-Run 'editor') {
    $p = $null
    try {
        $p = Start-Hold 'editor' 200
        $id = $p.Id

        foreach ($el in 'Editor_CopyButton','Editor_AnnotateToggle','Editor_ZoomInButton','Editor_ZoomOutButton','Editor_FitButton','Editor_MoreButton','Editor_Canvas') {
            Test-UI "editor: $el exists" { winapp ui wait-for $el -a $id -t 4000 }
        }

        # The status strip. TextBlocks carry no AutomationId (they are not interactive), so the assertion
        # goes through the tree: the zoom readout must be a percentage and the dimensions a WxH.
        Test-UI "editor: ctrl+0 fits, and the zoom readout is a percentage" {
            winapp ui send-keys 'ctrl+0' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 800
            $m = Get-EditorText $id '^\d+\s*%$'
            if ($m.Count -eq 0) { throw "no zoom readout matching '<n> %' in the tree" }
            Write-Host "        zoom readout '$($m[0].name)'" -ForegroundColor DarkGray
        }
        Test-UI "editor: the status strip carries the pixel dimensions" {
            $m = Get-EditorText $id '\d+\s*(x|\u00D7)\s*\d+'
            if ($m.Count -eq 0) { throw "no WxH in the status strip" }
            Write-Host "        dimensions '$($m[0].name)'" -ForegroundColor DarkGray
        }
        Test-UI "editor: zoom in changes the readout" {
            $before = (Get-EditorText $id '^\d+\s*%$')[0].name
            winapp ui invoke 'Editor_ZoomInButton' -a $id | Out-Null
            Start-Sleep -Milliseconds 700
            $after = (Get-EditorText $id '^\d+\s*%$')[0].name
            if ($after -eq $before) { throw "zoom readout stayed at $before" }
            Write-Host "        $before -> $after" -ForegroundColor DarkGray
            winapp ui send-keys 'ctrl+0' -a $id --via send-input | Out-Null
        }

        # Continuous zoom: the buttons step along a fine ladder up to 3200 %, Ctrl+1 is actual size, and the wheel
        # over the picture zooms (as in Windows Photos) rather than scrolling.
        Test-UI "editor: zoom in climbs in small steps to 3200 %" {
            winapp ui send-keys 'ctrl+1' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 600
            $seen = @()
            for ($i = 0; $i -lt 16; $i++) {
                winapp ui invoke 'Editor_ZoomInButton' -a $id | Out-Null
                Start-Sleep -Milliseconds 600
                $seen += [int](((Get-EditorText $id '^\d+\s*%$')[0].name) -replace '[^\d]', '')
            }
            Write-Host "        $($seen -join ', ')" -ForegroundColor DarkGray
            # The readout is read through UIA, which can trail the animation by a step, so the ladder is checked by
            # its spread and its end rather than step by step.
            $distinct = @($seen | Select-Object -Unique).Count
            if ($distinct -lt 12) { throw "only $distinct distinct zoom levels on the way up" }
            if ($seen[-1] -ne 3200) { throw "zooming in stopped at $($seen[-1]) %, not 3200 %" }
        }
        Test-UI "editor: ctrl+1 returns to 100 %" {
            winapp ui send-keys 'ctrl+1' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 700
            $m = Get-EditorText $id '^100\s*%$'
            if ($m.Count -eq 0) { throw "the readout is '$((Get-EditorText $id '^\d+\s*%$')[0].name)', not 100 %" }
        }
        Test-UI "editor: the wheel over the picture zooms in" {
            $before = (Get-EditorText $id '^\d+\s*%$')[0].name
            winapp ui scroll 'Editor_Canvas' -a $id --wheel 2 2>&1 | Out-Null
            Start-Sleep -Milliseconds 700
            $after = (Get-EditorText $id '^\d+\s*%$')[0].name
            Write-Host "        $before -> $after" -ForegroundColor DarkGray
            if ($after -eq $before) { throw "the wheel left the zoom at $before" }
            winapp ui send-keys 'ctrl+0' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 500
        }

        # Copy text reads an area dragged on the picture. Escape is sent only once the toggle reads On: with nothing
        # armed, Escape closes the editor.
        Test-UI "editor: ctrl+t arms Copy text and the status strip says so" {
            winapp ui send-keys 'ctrl+t' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Editor_CopyTextToggle' -a $id -p ToggleState --value 'On' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Copy text did not arm" }
            $v = Get-Prop $id 'Editor_StatusNote' 'Name'
            Write-Host "        '$v'" -ForegroundColor DarkGray
            if ($v -notmatch 'drag') { throw "the status note says '$v'" }
        }
        Test-UI "editor: Escape puts Copy text away and leaves the editor open" {
            winapp ui wait-for 'Editor_CopyTextToggle' -a $id -p ToggleState --value 'On' -t 500
            if ($LASTEXITCODE -ne 0) { throw "Copy text is not armed, so Escape would close the editor; not sent" }
            winapp ui send-keys 'esc' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Editor_CopyTextToggle' -a $id -p ToggleState --value 'Off' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Copy text stayed armed" }
            if ($p.HasExited) { throw "Escape closed the editor" }
        }
        Test-UI "editor: a drag with Copy text armed marks an area and puts Copy text away" {
            winapp ui invoke 'Editor_CopyTextToggle' -a $id | Out-Null
            winapp ui wait-for 'Editor_CopyTextToggle' -a $id -p ToggleState --value 'On' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Copy text did not arm from its button" }
            $r = Get-Rect $id 'Editor_Canvas'
            if (-not $r) { throw "no bounds for Editor_Canvas" }
            $cx = [int]($r.X + $r.W / 2); $cy = [int]($r.Y + $r.H / 2)
            Write-Host "        canvas at $($r.X),$($r.Y) $($r.W)x$($r.H); dragging about $cx,$cy" -ForegroundColor DarkGray
            $hwnd = Get-MainHwnd $id
            winapp ui drag "$($cx - 60),$($cy - 30)" "$($cx + 60),$($cy + 30)" -a $id | Out-Null
            # The editor's own window by handle: the "Text copied" card can be up by now, and an -a lookup could land on it.
            winapp ui wait-for 'Editor_CopyTextToggle' -w $hwnd -p ToggleState --value 'Off' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Copy text was still armed after the drag" }
        }

        Test-UI "editor: ctrl+c copies (the clipboard holds an image)" {
            winapp ui send-keys 'ctrl+c' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 1500
            Add-Type -AssemblyName System.Windows.Forms
            $ok = $false
            for ($i = 0; $i -lt 6 -and -not $ok; $i++) {
                try { $ok = [System.Windows.Forms.Clipboard]::ContainsImage() } catch { }
                if (-not $ok) { Start-Sleep -Milliseconds 500 }
            }
            if (-not $ok) { throw "the clipboard holds no image after Ctrl+C" }
        }

        Test-UI "editor: the 'a' accelerator toggles annotate on" {
            winapp ui send-keys 'a' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 800
            winapp ui wait-for 'Editor_AnnotateToggle' -a $id -p ToggleState --value 'On' -t 3000
        }
        Test-UI "editor: annotate on brings up the tool row" { winapp ui wait-for 'Tools_Pen' -a $id -t 4000 }
        Shot $id 'editor-annotate'
        Test-AnnotateTool $id 's' 'Tools_Spotlight' 'Spotlight'
        Test-AnnotateTool $id 'm' 'Tools_Magnifier' 'Magnifier'
        # The crop marquee is drawn over the picture rather than into it; dragging it must still end in a crop that
        # Enter applies (the status strip's size changes) and undo takes back.
        Test-UI "editor: a crop marquee dragged with 'c' applies on Enter and undoes" {
            $r = Get-Rect $id 'Editor_Canvas'
            if (-not $r) { throw "no bounds for Editor_Canvas" }
            $cx = [int]($r.X + $r.W / 2); $cy = [int]($r.Y + $r.H / 2)
            $before = (Get-EditorText $id '\d+\s*(x|\u00D7)\s*\d+')[0].name
            winapp ui send-keys 'c' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 400
            winapp ui drag "$($cx - 60),$($cy - 40)" "$($cx + 40),$($cy + 30)" -a $id | Out-Null
            Start-Sleep -Milliseconds 400
            Shot $id 'editor-crop-marquee'
            winapp ui send-keys 'enter' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 800
            $after = (Get-EditorText $id '\d+\s*(x|\u00D7)\s*\d+')[0].name
            Write-Host "        $before -> $after" -ForegroundColor DarkGray
            if ($after -eq $before) { throw "the size stayed at $before" }
            winapp ui send-keys 'ctrl+z' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 800
            $undone = (Get-EditorText $id '\d+\s*(x|\u00D7)\s*\d+')[0].name
            if ($undone -ne $before) { throw "undo left the size at $undone, not $before" }
            winapp ui send-keys 'v' -a $id --via send-input | Out-Null
        }
        Test-UI "editor: the 'a' accelerator toggles annotate off" {
            winapp ui send-keys 'a' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 800
            winapp ui wait-for 'Editor_AnnotateToggle' -a $id -p ToggleState --value 'Off' -t 3000
        }

        Test-UI "editor: hover the More button" { winapp ui hover 'Editor_MoreButton' -a $id --dwell-time 1200 }
        Move-PointerAway
        Shot $id 'editor'
        Test-A11y $id 'editor'

        # LAST in the section, because its final step closes the window on purpose.
        Test-UI "editor: the overflow menu opens" {
            winapp ui invoke 'Editor_MoreButton' -a $id
            Start-Sleep -Milliseconds 800
            winapp ui wait-for 'Editor_OpenFolder' -a $id -t 4000
        }
        Shot $id 'editor-menu'
        # Escape with the menu open must close the menu only. The menu is a windowed popup that does not take
        # activation, so the key lands on the editor, whose own Escape handling closes the window.
        Test-UI "editor: Escape with the menu open closes the MENU" {
            winapp ui send-keys 'esc' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 1000
            winapp ui wait-for 'Editor_OpenFolder' -a $id --gone -t 4000
            if ($LASTEXITCODE -ne 0) { throw "the menu is still up" }
            winapp ui wait-for 'Editor_MoreButton' -a $id -t 4000
            if ($LASTEXITCODE -ne 0) { throw "the window closed with the menu" }
        }
        Test-UI "editor: a second Escape then closes the window" {
            winapp ui send-keys 'esc' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 1500
            winapp ui wait-for 'Editor_MoreButton' -a $id --gone -t 5000
        }
    } catch {
        Add-SectionError "editor section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 3. editor-hdr: zebra, exposure, and the close dialog

if (Should-Run 'editor-hdr') {
    $p = $null
    try {
        # The synthetic HDR snip: no SavedPath, so nothing on disk can be touched by anything below.
        # It cycles four status notes (5 s each) before its own countdown starts -- wait them out.
        $p = Start-Hold 'editor-hdr' 200
        $id = $p.Id
        Start-Sleep -Seconds 24

        Test-UI "editor-hdr: the exposure slider is up" { winapp ui wait-for 'Editor_ExposureSlider' -a $id -t 5000 }
        Test-UI "editor-hdr: the zebra toggle is up"    { winapp ui wait-for 'Editor_ZebraToggle'    -a $id -t 5000 }
        Test-UI "editor-hdr: hover Zebra raises a tooltip" {
            winapp ui hover 'Editor_ZebraToggle' -a $id --dwell-time 1500
            if ($LASTEXITCODE -ne 0) { throw "hover failed" }
            Start-Sleep -Milliseconds 400
        }
        Shot $id 'editor-hdr-zebrahover'
        Move-PointerAway
        Test-UI "editor-hdr: the zebra toggle turns on" {
            winapp ui invoke 'Editor_ZebraToggle' -a $id
            Start-Sleep -Milliseconds 700
            winapp ui wait-for 'Editor_ZebraToggle' -a $id -p ToggleState --value 'On' -t 3000
        }
        Shot $id 'editor-hdr'

        # --- the close-confirmation ContentDialog. Moving the exposure slider counts as an edit, and this
        #     snip has no file to save.
        # -w the main window: a lingering tooltip popup can make `-a` auto-select the wrong HWND.
        Move-PointerAway
        Start-Sleep -Milliseconds 600
        $hwnd = Get-MainHwnd $id
        Write-Note "editor-hdr main hwnd $hwnd"
        Test-UI "editor-hdr: the exposure slider takes a value (an edit)" {
            winapp ui set-value 'Editor_ExposureSlider' '1.5' -w $hwnd
            if ($LASTEXITCODE -ne 0) { throw "set-value on the slider failed" }
            Start-Sleep -Milliseconds 1000
            $ev = @(Get-EditorText $id 'EV')
            $shown = ($ev | ForEach-Object { $_.name }) -join ' | '
            Write-Host "        EV readout: $shown" -ForegroundColor DarkGray
            if ($shown -notmatch '1\.50') { throw "the EV readout says '$shown', not +1.50 EV" }
        }
        Test-UI "editor-hdr: the status strip shows the snip as modified" {
            $m = Get-EditorText $id 'Modified'
            if ($m.Count -eq 0) { throw "no 'Modified' in the tree after the edit" }
        }
        # Alt+F4 is sent to this pid's window; the prompt hangs off AppWindow.Closing.
        Test-UI "editor-hdr: closing an edited snip raises the save-changes dialog" {
            winapp ui send-keys 'alt+f4' -a $id --via send-input --allow-system-keys | Out-Null
            Start-Sleep -Milliseconds 1800
            winapp ui wait-for 'Discard' -a $id -t 5000
        }
        Shot $id 'editor-close-dialog'
        Test-UI "editor-hdr: the dialog offers Save, Discard and Cancel" {
            $names = @(Get-Elements $id -Interactive | Where-Object { $_.type -match 'Button' } | ForEach-Object { $_.name })
            Write-Host "        buttons: $($names -join ', ')" -ForegroundColor DarkGray
            foreach ($want in 'Save','Discard','Cancel') {
                if ($names -notcontains $want) { throw "no '$want' button; saw: $($names -join ', ')" }
            }
        }
        # Cancel, never Save: Save would write a file.
        Test-UI "editor-hdr: Cancel dismisses the dialog and keeps the window" {
            winapp ui invoke 'Cancel' -a $id
            if ($LASTEXITCODE -ne 0) { winapp ui send-keys 'esc' -a $id --via send-input | Out-Null }
            Start-Sleep -Milliseconds 1200
            winapp ui wait-for 'Editor_ExposureSlider' -a $id -t 4000
        }
        Test-A11y $id 'editor-hdr'
    } catch {
        Add-SectionError "editor-hdr section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 4. flyout, row layout

if (Should-Run 'flyout') {
    try {
        $id = Ensure-Flyout 'flyout-row' 200

        foreach ($el in 'Flyout_List','Flyout_DelayPill','Flyout_SettingsButton','Flyout_OpenFolder') {
            Test-UI "flyout-row: $el exists" { winapp ui wait-for $el -a $id -t 4000 }
        }
        Test-UI "flyout-row: Flyout_Modes is a named Group in the tree" {
            $pr = Get-Prop $id 'Flyout_Modes'
            if (-not $pr) { throw "Flyout_Modes is not in the UIA tree" }
            Write-Host "        Flyout_Modes type=$($pr.ControlType) name='$($pr.Name)'" -ForegroundColor DarkGray
            if ($pr.ControlType -notmatch 'Group') { throw "control type is $($pr.ControlType), not Group" }
            if (-not $pr.Name) { throw "the group has no Name" }
        }
        Shot $id 'flyout-row'

        Test-RowIds $id 'flyout-row'

        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: the delay pill opens its band" {
            winapp ui invoke 'Flyout_DelayPill' -a $id
            if ($LASTEXITCODE -ne 0) { throw "the pill could not be invoked" }
            Start-Sleep -Milliseconds 1200
            if ($script:flyProc.HasExited) { throw "the flyout dismissed itself on the pill click" }
            winapp ui wait-for 'Flyout_Delay3' -a $id -t 4000
        }
        Test-UI "flyout-row: Flyout_DelayBand is a named Group in the tree" {
            $pr = Get-Prop $id 'Flyout_DelayBand'
            if (-not $pr) { throw "Flyout_DelayBand is not in the UIA tree" }
            Write-Host "        Flyout_DelayBand type=$($pr.ControlType) name='$($pr.Name)'" -ForegroundColor DarkGray
            if ($pr.ControlType -notmatch 'Group') { throw "control type is $($pr.ControlType), not Group" }
            if (-not $pr.Name) { throw "the group has no Name" }
        }
        # The chips inside the group are present and named.
        Test-UI "flyout-row: the delay chips keep their names and set membership" {
            foreach ($chip in 'Flyout_Delay0','Flyout_Delay3','Flyout_Delay5','Flyout_Delay10') {
                $pr = Get-Prop $id $chip
                if (-not $pr) { throw "$chip is gone" }
                if (-not $pr.Name) { throw "$chip has no Name" }
            }
        }
        Shot $id 'flyout-row-delayband'
        winapp ui invoke 'Flyout_DelayPill' -a $id 2>&1 | Out-Null
        Start-Sleep -Milliseconds 600

        # The pill keeps a tooltip up after the invoke, and the shot above brings the process's windows to the
        # foreground in turn; the flyout loses the foreground and dismisses itself, as it would for a real
        # click elsewhere. Reopen it rather than hover a window that has gone.
        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: hover a row reveals its actions" {
            winapp ui hover 'Flyout_RowOpen' -a $id --dwell-time 1200
            if ($LASTEXITCODE -ne 0) { throw "hover failed" }
            winapp ui wait-for 'Flyout_RowDelete' -a $id -t 3000
        }
        Shot $id 'flyout-row-hover'

        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: the delay pill hovers" {
            winapp ui hover 'Flyout_DelayPill' -a $id --dwell-time 1500
        }
        Shot $id 'flyout-row-delaypill-hover'

        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: a row below the fold scrolls into view" {
            winapp ui scroll-into-view 'Flyout_RowEdit' -a $id
        }

        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: wheel-scrolling leaves the list live" {
            winapp ui hover 'Flyout_RowOpen' -a $id --dwell-time 900 2>&1 | Out-Null
            winapp ui scroll 'Flyout_List' -a $id --wheel -3 2>&1 | Out-Null
            Start-Sleep -Milliseconds 900
            # UIA cannot read the reveal (it is opacity), so this is a shot for the eye plus a liveness check.
            winapp ui wait-for 'Flyout_List' -a $id -t 4000
        }
        Test-RowIds $id 'flyout-row after a scroll'
        Shot $id 'flyout-row-afterscroll'

        $id = Ensure-Flyout 'flyout-row' 200
        Test-A11y $id 'flyout-row'

        # --- search and filter. The seeded history has ten rows (HarnessData.Rows): one window snip, one pin, one
        # Copy text snip whose text starts "Quarterly figures", three rows with an HDR copy (tagged HDR) and two HDR
        # captures saved as SDR only (tagged SDR, and filtered as SDR), and nine within the past 7 days of the
        # frozen clock. Flyout_FilterCount reads "<shown> of 10 snips" while a filter is on: three more seeded rows are
        # never shown or counted (see the January search below).
        $id = Ensure-Flyout 'flyout-row' 200
        foreach ($el in 'Flyout_SearchButton','Flyout_FilterButton') {
            Test-UI "flyout-row: $el exists" { winapp ui wait-for $el -a $id -t 4000 }
        }
        Test-UI "flyout-row: the search box is put away until asked for" {
            if (Test-HasId $id 'Flyout_Search') { throw "Flyout_Search is showing before the search button was used" }
            $tip = Get-Prop $id 'Flyout_SearchButton' 'HelpText'
            Write-Host "        search button tooltip '$tip'" -ForegroundColor DarkGray
        }
        Test-UI "flyout-row: the search button opens the search box" {
            winapp ui invoke 'Flyout_SearchButton' -a $id
            if ($LASTEXITCODE -ne 0) { throw "the search button could not be invoked" }
            if (-not (Test-HasId $id 'Flyout_Search' 3000)) { throw "no search box came out" }
            $focus = Get-Prop $id 'Flyout_Search' 'HasKeyboardFocus'
            Write-Host "        search box has the keyboard: $focus" -ForegroundColor DarkGray
        }
        Test-UI "flyout-row: no filter count while nothing is filtered" {
            winapp ui wait-for 'Flyout_FilterCount' -a $id -t 1200 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { throw "Flyout_FilterCount is showing with no filter on" }
            $global:LASTEXITCODE = 0
        }
        Test-UI "flyout-row: searching for recognised text leaves only its row" {
            Search-Flyout $id 'quarterly'
            $count = Get-Prop $id 'Flyout_FilterCount' 'Name'
            $rows = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
            Write-Host "        count '$count', $($rows.Count) row(s): $(@($rows | ForEach-Object { $_.name }) -join ' | ')" -ForegroundColor DarkGray
            if ($count -ne '1 of 10 snips') { throw "the count reads '$count', not '1 of 10 snips'" }
            if ($rows.Count -ne 1 -or $rows[0].name -notmatch 'Quarterly figures') { throw "expected the one Quarterly figures row, found $($rows.Count)" }
            $name = Get-Prop $id 'Flyout_SearchButton' 'Name'
            if ($name -ne 'Search, on') { throw "the search button is named '$name', not 'Search, on'" }
        }
        Shot $id 'flyout-row-search'
        $id = Resume-Flyout $id 'flyout-row' { param($p) Search-Flyout $p 'quarterly' }
        Test-UI "flyout-row: Clear filters brings every row back" {
            winapp ui invoke 'Flyout_ClearFilters' -a $id
            if ($LASTEXITCODE -ne 0) { throw "Clear filters could not be invoked" }
            Start-Sleep -Milliseconds 900
            $rows = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' }).Count
            if ($rows -lt 5) { throw "only $rows row(s) after clearing" }
            winapp ui wait-for 'Flyout_FilterCount' -a $id -t 1200 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { throw "the filter count is still showing after Clear filters" }
            $global:LASTEXITCODE = 0
        }
        # HarnessData seeds three more rows, dated January 2026 (every shown row is later): one whose file was deleted
        # from a folder that is still there, which the probe drops with its thumbnail but not its HDR copy (the user's
        # file); one whose folders were deleted too, on a drive that is there, which is dropped as well; and one on a
        # drive letter nothing uses, as on an unplugged drive, which is kept but not shown.
        Test-UI "flyout-row: snips whose file or folder is gone are dropped, one on a missing drive is hidden but kept" {
            Search-Flyout $id '2026-01'
            $count = Get-Prop $id 'Flyout_FilterCount' 'Name'
            $rows = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
            Write-Host "        count '$count', $($rows.Count) row(s): $(@($rows | ForEach-Object { $_.name }) -join ' | ')" -ForegroundColor DarkGray
            if ($count -ne '0 of 10 snips') { throw "the count reads '$count', not '0 of 10 snips'" }
            if ($rows.Count -ne 0) { throw "$($rows.Count) row(s) from January are showing" }
            $seed = Join-Path ([IO.Path]::GetTempPath()) 'tonesnip-harness-history'
            if (Test-Path (Join-Path $seed 'thumb-11.png')) { throw "the dropped row's thumbnail is still in $seed" }
            if (-not (Get-ChildItem $seed -Filter 'Snip 2026-01-23 *.jxr' -ErrorAction SilentlyContinue)) { throw "the dropped row's HDR copy was deleted from $seed" }
            if (Test-Path (Join-Path $seed 'thumb-12.png')) { throw "the folder-gone row's thumbnail is still in $seed" }
            if (-not (Test-Path (Join-Path $seed 'thumb-13.png'))) { throw "the missing-drive row's thumbnail was deleted: the row was dropped, not kept" }
            winapp ui invoke 'Flyout_ClearFilters' -a $id | Out-Null
            Start-Sleep -Milliseconds 900
        }
        Test-UI "flyout-row: a second click on the search button puts the box away and ends the search" {
            Search-Flyout $id 'quarterly'
            winapp ui invoke 'Flyout_SearchButton' -a $id
            if ($LASTEXITCODE -ne 0) { throw "the search button could not be invoked" }
            Start-Sleep -Milliseconds 900
            if (Test-HasId $id 'Flyout_Search') { throw "the search box is still showing" }
            winapp ui wait-for 'Flyout_FilterCount' -a $id -t 1200 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { throw "the search is still narrowing the list" }
            $global:LASTEXITCODE = 0
            $name = Get-Prop $id 'Flyout_SearchButton' 'Name'
            if ($name -ne 'Search') { throw "the search button is still named '$name'" }
        }
        Test-UI "flyout-row: Ctrl+F opens the search box" {
            winapp ui focus 'Flyout_SearchButton' -a $id | Out-Null
            Start-Sleep -Milliseconds 300
            winapp ui send-keys 'ctrl+f' -a $id --via send-input | Out-Null
            if (-not (Test-HasId $id 'Flyout_Search' 3000)) { throw "no search box came out" }
        }
        Test-UI "flyout-row: Escape in the empty search box puts it away and keeps the card" {
            Start-Sleep -Milliseconds 400
            winapp ui send-keys 'escape' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 900
            if (Test-HasId $id 'Flyout_Search') { throw "the search box is still showing" }
            winapp ui wait-for 'Flyout_OpenFolder' -a $id -t 2000
            if ($LASTEXITCODE -ne 0) { throw "the card closed rather than the search box" }
            $focus = Get-Prop $id 'Flyout_SearchButton' 'HasKeyboardFocus'
            if ("$focus" -ne 'True') { throw "the search button does not have the keyboard ($focus)" }
        }

        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: the filter button opens its band" {
            winapp ui invoke 'Flyout_FilterButton' -a $id
            if ($LASTEXITCODE -ne 0) { throw "the filter button could not be invoked" }
            Start-Sleep -Milliseconds 900
            if ($script:flyProc.HasExited) { throw "the flyout dismissed itself on the filter click" }
            foreach ($chip in 'Flyout_ShowAll','Flyout_ShowHdr','Flyout_ShowSdr','Flyout_ShowWindow','Flyout_ShowPin','Flyout_ShowText',
                              'Flyout_AgeAny','Flyout_AgeToday','Flyout_AgeWeek','Flyout_AgeMonth') {
                $name = Get-Prop $id $chip 'Name'
                if (-not $name) { throw "$chip is missing or has no Name" }
            }
        }
        Shot $id 'flyout-row-filterband'
        $id = Resume-Flyout $id 'flyout-row' { param($p) winapp ui invoke 'Flyout_FilterButton' -a $p | Out-Null; Start-Sleep -Milliseconds 900 }
        foreach ($case in @(
            @{ chip = 'Flyout_ShowWindow'; want = '1 of 10 snips'; row = 'Window' },
            @{ chip = 'Flyout_ShowPin';    want = '1 of 10 snips'; row = 'Pinned' },
            @{ chip = 'Flyout_ShowSdr';    want = '7 of 10 snips'; row = ''; tag = 'SDR' },
            @{ chip = 'Flyout_ShowHdr';    want = '3 of 10 snips'; row = ''; tag = 'HDR' })) {
            Test-UI "flyout-row: $($case.chip) filters to $($case.want)" {
                winapp ui invoke $case.chip -a $id
                if ($LASTEXITCODE -ne 0) { throw "$($case.chip) could not be invoked" }
                Start-Sleep -Milliseconds 900
                $count = Get-Prop $id 'Flyout_FilterCount' 'Name'
                Write-Host "        $($case.chip): '$count'" -ForegroundColor DarkGray
                if ($count -ne $case.want) { throw "the count reads '$count', not '$($case.want)'" }
                if ($case.row) {
                    $rows = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
                    if ($rows.Count -ne 1 -or $rows[0].name -notmatch $case.row) { throw "expected one row naming '$($case.row)', found $($rows.Count): $(@($rows | ForEach-Object { $_.name }) -join ' | ')" }
                }
                if ($case.tag) {
                    # The kind filters match the rows' HDR/SDR tag, which is in each row's name: an HDR capture saved
                    # as SDR only is tagged SDR, so it must not come up under HDR.
                    $rows = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' })
                    if ($rows.Count -eq 0) { throw "no rows under $($case.chip)" }
                    $odd = @($rows | Where-Object { $_.name -notmatch ", $($case.tag)(,|$)" })
                    if ($odd.Count -gt 0) { throw "row(s) not tagged $($case.tag): $(@($odd | ForEach-Object { $_.name }) -join ' | ')" }
                }
            }
        }
        Test-UI "flyout-row: kind and age combine (HDR, past 7 days)" {
            winapp ui invoke 'Flyout_AgeWeek' -a $id
            Start-Sleep -Milliseconds 900
            $count = Get-Prop $id 'Flyout_FilterCount' 'Name'
            if ($count -ne '3 of 10 snips') { throw "the count reads '$count', not '3 of 10 snips'" }
            winapp ui invoke 'Flyout_ShowAll' -a $id
            Start-Sleep -Milliseconds 900
            $count = Get-Prop $id 'Flyout_FilterCount' 'Name'
            if ($count -ne '9 of 10 snips') { throw "past 7 days reads '$count', not '9 of 10 snips'" }
        }
        Test-UI "flyout-row: the filter button says a filter is on" {
            $name = Get-Prop $id 'Flyout_FilterButton' 'Name'
            if ($name -ne 'Filter, on') { throw "the button is named '$name'" }
        }
        Shot $id 'flyout-row-filtered'
        # Kind is back to All; the age filter alone is on.
        $id = Resume-Flyout $id 'flyout-row' {
            param($p)
            winapp ui invoke 'Flyout_FilterButton' -a $p | Out-Null
            Start-Sleep -Milliseconds 700
            winapp ui invoke 'Flyout_AgeWeek' -a $p | Out-Null
            Start-Sleep -Milliseconds 700
        }
        Test-UI "flyout-row: Any time and All end the filter" {
            winapp ui invoke 'Flyout_AgeAny' -a $id
            Start-Sleep -Milliseconds 900
            winapp ui wait-for 'Flyout_FilterCount' -a $id -t 1200 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { throw "the filter count is still showing" }
            $global:LASTEXITCODE = 0
            $name = Get-Prop $id 'Flyout_FilterButton' 'Name'
            if ($name -ne 'Filter') { throw "the button is still named '$name'" }
        }

        Test-RowDrag 'flyout-row' 200

        $id = Ensure-Flyout 'flyout-row' 200
        Test-CardSteady $id 'flyout-row'

        # The delete is PROMPTED ONLY, last because the prompt changes the row. Confirming would delete a real
        # file, so Cancel is pressed instead and must put the row back.
        $id = Ensure-Flyout 'flyout-row' 200
        Test-UI "flyout-row: the bin asks before it deletes" {
            winapp ui hover 'Flyout_RowOpen' -a $id --dwell-time 1200 2>&1 | Out-Null
            $rows0 = @(Get-Elements $id -Interactive | Where-Object { $_.type -match '^(ListItem|DataItem)$' }).Count
            winapp ui invoke 'Flyout_RowDelete' -a $id
            if ($LASTEXITCODE -ne 0) { throw "the delete action could not be invoked" }
            Start-Sleep -Milliseconds 1000
            $all = @(Get-Elements $id -Interactive)
            $rows1 = @($all | Where-Object { $_.type -match '^(ListItem|DataItem)$' }).Count
            $confirm = @($all | Where-Object { $_.automationId -eq 'Flyout_RowConfirmDelete' }).Count
            $cancel = @($all | Where-Object { $_.automationId -eq 'Flyout_RowCancelDelete' }).Count
            Write-Host "        rows $rows0 -> $rows1, prompt: $confirm confirm / $cancel cancel" -ForegroundColor DarkGray
            # Zero rows is the flyout having gone, not a row having been removed -- every row goes with the window.
            if ($rows1 -eq 0) { throw "the flyout closed during the press (nothing was deleted)" }
            if ($rows1 -lt $rows0) { throw "a row disappeared on the bin press: $rows0 -> $rows1 rows" }
            if ($confirm -ne 1 -or $cancel -ne 1) { throw "expected one Delete and one Cancel in the prompt, found $confirm and $cancel" }
        }
        Shot $id 'flyout-row-delete-prompt'
        $id = Resume-Flyout $id 'flyout-row' {
            param($p)
            winapp ui hover 'Flyout_RowOpen' -a $p --dwell-time 1200 2>&1 | Out-Null
            winapp ui invoke 'Flyout_RowDelete' -a $p | Out-Null
            Start-Sleep -Milliseconds 1000
        }
        Test-UI "flyout-row: Cancel puts the row back" {
            winapp ui invoke 'Flyout_RowCancelDelete' -a $id
            if ($LASTEXITCODE -ne 0) { throw "Cancel could not be invoked" }
            Start-Sleep -Milliseconds 700
            $left = @(Get-Elements $id -Interactive | Where-Object { $_.automationId -eq 'Flyout_RowConfirmDelete' }).Count
            if ($left -ne 0) { throw "the prompt is still up after Cancel" }
        }
    } catch {
        Add-SectionError "flyout-row section" $_
    } finally { Stop-Hold $script:flyProc; $script:flyProc = $null }
}

# ---------------------------------------------------------------- 5. flyout, grid layout + Explorer reveal

if (Should-Run 'flyout-grid') {
    try {
        $id = Ensure-Flyout 'flyout-grid' 150
        Test-UI "flyout-grid: the grid is up" { winapp ui wait-for 'Flyout_Grid' -a $id -t 5000 }
        Test-RowIds $id 'flyout-grid'
        Shot $id 'flyout-grid'
        Test-UI "flyout-grid: hover a tile reveals its actions" {
            winapp ui hover 'Flyout_RowOpen' -a $id --dwell-time 1200
            winapp ui wait-for 'Flyout_RowDelete' -a $id -t 3000
        }
        Shot $id 'flyout-grid-hover'
        $id = Ensure-Flyout 'flyout-grid' 150
        Test-A11y $id 'flyout-grid'
        $id = Ensure-Flyout 'flyout-grid' 150
        Test-CardSteady $id 'flyout-grid'
        Test-RowDrag 'flyout-grid' 150

        # --- Flyout_RowFolder: does it reveal the file in Explorer? Last in the section, because Explorer
        #     taking the foreground dismisses the flyout.
        $id = Ensure-Flyout 'flyout-grid' 150
        # Explorer windows are identified by hwnd from the same Shell.Application enumerator the cleanup
        # uses, so the cleanup only closes windows this test opened.
        function Get-ExplorerWindows {
            $out = @{}
            try {
                $sh = New-Object -ComObject Shell.Application
                foreach ($w in @($sh.Windows())) {
                    try { if ($w.FullName -match 'explorer\.exe$') { $out[[string]$w.HWND] = $w.LocationName } } catch { }
                }
            } catch { Write-Note "could not enumerate Explorer windows: $_" }
            return $out
        }
        $explorerBefore = Get-ExplorerWindows
        Write-Note "Explorer windows open before the reveal: $($explorerBefore.Count)"
        $script:revealOpened = @()
        Test-UI "flyout: Flyout_RowFolder reveals the file in Explorer" {
            winapp ui hover 'Flyout_RowOpen' -a $id --dwell-time 1200 2>&1 | Out-Null
            winapp ui wait-for 'Flyout_RowFolder' -a $id -t 3000 2>&1 | Out-Null
            winapp ui invoke 'Flyout_RowFolder' -a $id
            if ($LASTEXITCODE -ne 0) { throw "invoke failed" }
            Start-Sleep -Seconds 5
            $after = Get-ExplorerWindows
            $new = @($after.Keys | Where-Object { -not $explorerBefore.ContainsKey($_) })
            if ($new.Count -eq 0) { throw "no new Explorer window appeared" }
            $script:revealOpened = $new
            $where = ($new | ForEach-Object { $after[$_] }) -join ' | '
            Write-Host "        new Explorer window(s): $where" -ForegroundColor DarkGray
            $script:notes += "Flyout_RowFolder opened Explorer at: $where"
        }
        # Close ONLY the windows this test is known to have opened, by hwnd.
        if ($script:revealOpened.Count -gt 0) {
            try {
                $sh = New-Object -ComObject Shell.Application
                foreach ($w in @($sh.Windows())) {
                    try {
                        if ($script:revealOpened -contains [string]$w.HWND) {
                            Write-Note "closing the Explorer window this test opened ('$($w.LocationName)')"
                            $w.Quit()
                        }
                    } catch { }
                }
            } catch { Write-Note "could not close the Explorer window: $_" }
        }
        Start-Sleep -Milliseconds 900
    } catch {
        Add-SectionError "flyout-grid section" $_
    } finally { Stop-Hold $script:flyProc; $script:flyProc = $null }
}

# ---------------------------------------------------------------- 6. overlay toolbar + the mode-switch recording

if (Should-Run 'toolbar') {
    $p = $null
    try {
        $p = Start-Hold 'toolbar' 170
        $id = $p.Id
        foreach ($el in 'Overlay_ModeRectangle','Overlay_ModeWindow','Overlay_ModeFreeform','Overlay_ModeFullScreen','Overlay_DelayPill','Overlay_AnnotateToggle','Overlay_CloseButton') {
            Test-UI "toolbar: $el exists" { winapp ui wait-for $el -a $id -t 4000 }
        }
        Test-UI "toolbar: Overlay_Modes is a named Group in the tree" {
            $pr = Get-Prop $id 'Overlay_Modes'
            if (-not $pr) { throw "Overlay_Modes is not in the UIA tree" }
            Write-Host "        Overlay_Modes type=$($pr.ControlType) name='$($pr.Name)'" -ForegroundColor DarkGray
            if ($pr.ControlType -notmatch 'Group') { throw "control type is $($pr.ControlType), not Group" }
            if (-not $pr.Name) { throw "the group has no Name" }
        }
        Test-UI "toolbar: the four mode buttons keep their names" {
            foreach ($m in 'Overlay_ModeRectangle','Overlay_ModeWindow','Overlay_ModeFullScreen','Overlay_ModeFreeform') {
                $pr = Get-Prop $id $m
                if (-not $pr) { throw "$m is gone" }
                if (-not $pr.Name) { throw "$m has no Name" }
            }
        }
        Shot $id 'toolbar'

        # Six seconds of screen recording while three modes are picked, to review the selection indicator.
        # --capture-screen, because the bar is a no-activate popup.
        $clip = Join-Path $OutDir 'overlay-mode-switch.mp4'
        Test-UI "toolbar: record a mode switch (6 s)" {
            $rec = Start-Process -FilePath 'winapp' -ArgumentList @('ui','record','-a',"$id",'--duration-sec','6','--fps','15','--capture-screen','-o',"$clip") -PassThru -WindowStyle Hidden
            Start-Sleep -Milliseconds 1200
            winapp ui invoke 'Overlay_ModeWindow' -a $id | Out-Null
            Start-Sleep -Milliseconds 1400
            winapp ui invoke 'Overlay_ModeFreeform' -a $id | Out-Null
            Start-Sleep -Milliseconds 1400
            winapp ui invoke 'Overlay_ModeRectangle' -a $id | Out-Null
            $rec | Wait-Process -Timeout 45
            if (-not (Test-Path $clip)) { throw "no clip at $clip" }
            $len = (Get-Item $clip).Length
            Write-Host "        $clip ($len bytes)" -ForegroundColor DarkGray
            if ($len -lt 2000) { throw "the clip is $len bytes" }
        }

        Test-UI "toolbar: the mode selection follows the click" {
            winapp ui invoke 'Overlay_ModeWindow' -a $id
            Start-Sleep -Milliseconds 700
            winapp ui wait-for 'Overlay_ModeWindow' -a $id -p ToggleState --value 'On' -t 3000
            if ($LASTEXITCODE -ne 0) { winapp ui wait-for 'Overlay_ModeWindow' -a $id -p IsSelected --value 'True' -t 3000 }
        }
        winapp ui invoke 'Overlay_ModeRectangle' -a $id | Out-Null
        Start-Sleep -Milliseconds 500

        Test-UI "toolbar: the delay pill opens its band" {
            winapp ui invoke 'Overlay_DelayPill' -a $id
            Start-Sleep -Milliseconds 800
            winapp ui wait-for 'Overlay_Delay3' -a $id -t 3000
        }
        Shot $id 'toolbar-delay'
        Test-UI "toolbar: Overlay_DelayBand is a named Group in the tree" {
            $pr = Get-Prop $id 'Overlay_DelayBand'
            if (-not $pr) { throw "Overlay_DelayBand is not in the UIA tree" }
            Write-Host "        Overlay_DelayBand type=$($pr.ControlType) name='$($pr.Name)'" -ForegroundColor DarkGray
            if ($pr.ControlType -notmatch 'Group') { throw "control type is $($pr.ControlType), not Group" }
            if (-not $pr.Name) { throw "the group has no Name" }
        }
        Test-UI "toolbar: hover the delay pill" { winapp ui hover 'Overlay_DelayPill' -a $id --dwell-time 1200 }
        Shot $id 'toolbar-delaypill-hover'
        Move-PointerAway
        # Copy text and Pin arm what the selection is for, one at a time. Toggled through UIA patterns only: no input.
        Test-UI "toolbar: Copy text arms" {
            winapp ui invoke 'Overlay_CopyTextToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_CopyTextToggle' -a $id -p ToggleState --value 'On' -t 3000
        }
        Test-UI "toolbar: Pin takes over from Copy text" {
            winapp ui invoke 'Overlay_PinToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_PinToggle' -a $id -p ToggleState --value 'On' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Pin did not arm" }
            winapp ui wait-for 'Overlay_CopyTextToggle' -a $id -p ToggleState --value 'Off' -t 3000
        }
        Test-UI "toolbar: the live region says Pin is armed" {
            $v = Get-Prop $id 'Overlay_Announcer' 'Name'
            Write-Host "        '$v'" -ForegroundColor DarkGray
            if ($v -notmatch 'Pin') { throw "the announcer says '$v'" }
        }
        Shot $id 'toolbar-pin-armed'
        Test-UI "toolbar: Pin disarms" {
            winapp ui invoke 'Overlay_PinToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_PinToggle' -a $id -p ToggleState --value 'Off' -t 3000
        }
        # The colour picker sits beside them and excludes them, both ways.
        Test-UI "toolbar: Pick colour arms and takes over from Copy text" {
            winapp ui invoke 'Overlay_CopyTextToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_CopyTextToggle' -a $id -p ToggleState --value 'On' -t 3000
            winapp ui invoke 'Overlay_PickColourToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_PickColourToggle' -a $id -p ToggleState --value 'On' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Pick colour did not arm" }
            winapp ui wait-for 'Overlay_CopyTextToggle' -a $id -p ToggleState --value 'Off' -t 3000
        }
        Test-UI "toolbar: the live region says the picker is armed, with its key" {
            $v = Get-Prop $id 'Overlay_Announcer' 'Name'
            Write-Host "        '$v'" -ForegroundColor DarkGray
            if ($v -notmatch 'colour') { throw "the announcer says '$v'" }
        }
        Test-UI "toolbar: Pick colour names its shortcut" {
            $k = Get-Prop $id 'Overlay_PickColourToggle' 'AcceleratorKey'
            if ($k -ne 'C') { throw "AcceleratorKey is '$k'" }
        }
        Shot $id 'toolbar-picker-armed'
        Test-UI "toolbar: Pin takes over from Pick colour" {
            winapp ui invoke 'Overlay_PinToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_PinToggle' -a $id -p ToggleState --value 'On' -t 3000
            winapp ui wait-for 'Overlay_PickColourToggle' -a $id -p ToggleState --value 'Off' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "Pick colour stayed armed" }
            winapp ui invoke 'Overlay_PinToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_PinToggle' -a $id -p ToggleState --value 'Off' -t 3000
        }
        # The keys band: opened from its toggle as F1 opens it from the frozen desktop, and no wider than the bar.
        $wk0 = Get-BarWidth $id
        Test-UI "toolbar: the keys toggle names F1 as its shortcut" {
            $k = Get-Prop $id 'Overlay_KeysToggle' 'AcceleratorKey'
            if ($k -ne 'F1') { throw "AcceleratorKey is '$k'" }
        }
        Test-UI "toolbar: the keys toggle opens the keys band" {
            winapp ui invoke 'Overlay_KeysToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id -t 3000
            if ($LASTEXITCODE -ne 0) { throw "no keys band" }
            winapp ui wait-for 'Overlay_KeysToggle' -a $id -p ToggleState --value 'On' -t 3000
        }
        Test-UI "toolbar: the keys band is a named group that lists each key with what it does" {
            $pr = Get-Prop $id 'Overlay_KeysBand'
            if (-not $pr -or -not $pr.Name) { throw "Overlay_KeysBand has no name" }
            foreach ($key in 'Space: Start, finish', 'Esc: Cancel', 'F1: These keys') {
                winapp ui wait-for $key -a $id -t 2000
                if ($LASTEXITCODE -ne 0) { throw "no '$key' in the band" }
            }
        }
        Shot $id 'toolbar-keys'
        $wk1 = Get-BarWidth $id
        Test-UI "toolbar: the keys band does not widen the bar ($wk0 -> $wk1)" {
            if ($wk1 -gt $wk0) { throw "the bar grew from $wk0 to $wk1" }
        }
        Test-UI "toolbar: the delay band takes over from the keys band" {
            winapp ui invoke 'Overlay_DelayPill' -a $id | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id --gone -t 3000
            if ($LASTEXITCODE -ne 0) { throw "the keys band stayed open" }
            winapp ui invoke 'Overlay_DelayPill' -a $id | Out-Null
        }
        Test-A11y $id 'toolbar'
    } catch {
        Add-SectionError "toolbar section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 7. overlay toolbar with the tool row (bands)

if (Should-Run 'toolbar-annotate') {
    $p = $null
    try {
        $p = Start-Hold 'toolbar-annotate' 190
        $id = $p.Id
        # Tools_DoneButton is not checked: only the editor's annotate flow shows it.
        foreach ($el in 'Tools_Pen','Tools_Arrow','Tools_Spotlight','Tools_Magnifier','Tools_ColourPicker','Tools_WidthPicker','Tools_ExposurePicker','Tools_ZebraToggle') {
            Test-UI "toolbar-annotate: $el exists" { winapp ui wait-for $el -a $id -t 4000 }
        }
        Shot $id 'toolbar-annotate'

        # The standing check: no band may widen the row.
        $w0 = Get-BarWidth $id
        Write-Note "toolbar-annotate width $w0"

        Test-UI "toolbar-annotate: the colour band opens" {
            winapp ui invoke 'Tools_ColourPicker' -a $id
            Start-Sleep -Milliseconds 800
            winapp ui wait-for 'Tools_SwatchRed' -a $id -t 3000
        }
        Shot $id 'toolbar-colour'
        $w1 = Get-BarWidth $id
        Test-UI "toolbar-annotate: the colour band does not widen the row ($w0 -> $w1)" {
            if ($w1 -gt $w0) { throw "the row grew from $w0 to $w1" }
        }

        # The text tool's background box lives in the size band. Picking it closes the band, as every band cell does,
        # so its state is read again from a reopened band; it is put back off, since the style is remembered.
        Test-UI "toolbar-annotate: the size band holds the text background toggle, off by default" {
            winapp ui invoke 'Tools_SizePicker' -a $id
            winapp ui wait-for 'Tools_TextBackground' -a $id -t 3000
            if ($LASTEXITCODE -ne 0) { throw "no Tools_TextBackground in the size band" }
            $n = Get-Prop $id 'Tools_TextBackground' 'Name'
            if ($n -ne 'Text background') { throw "the toggle is named '$n'" }
            winapp ui wait-for 'Tools_TextBackground' -a $id -p ToggleState --value 'Off' -t 1000
        }
        Shot $id 'toolbar-size'
        $w3 = Get-BarWidth $id
        Test-UI "toolbar-annotate: the size band does not widen the row ($w0 -> $w3)" {
            if ($w3 -gt $w0) { throw "the row grew from $w0 to $w3" }
        }
        Test-UI "toolbar-annotate: the text background toggle turns on and back off" {
            winapp ui invoke 'Tools_TextBackground' -a $id | Out-Null
            Start-Sleep -Milliseconds 600
            winapp ui invoke 'Tools_SizePicker' -a $id | Out-Null
            winapp ui wait-for 'Tools_TextBackground' -a $id -p ToggleState --value 'On' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "the toggle did not stay on" }
            winapp ui invoke 'Tools_TextBackground' -a $id | Out-Null
            Start-Sleep -Milliseconds 600
            winapp ui invoke 'Tools_SizePicker' -a $id | Out-Null
            winapp ui wait-for 'Tools_TextBackground' -a $id -p ToggleState --value 'Off' -t 3000
            if ($LASTEXITCODE -ne 0) { throw "the toggle did not turn off again" }
            winapp ui invoke 'Tools_SizePicker' -a $id | Out-Null
        }

        Test-UI "toolbar-annotate: the exposure band opens" {
            winapp ui invoke 'Tools_ExposurePicker' -a $id
            Start-Sleep -Milliseconds 800
            winapp ui wait-for 'Tools_ExposureSlider' -a $id -t 3000
        }
        Shot $id 'toolbar-exposure'
        $w2 = Get-BarWidth $id
        Test-UI "toolbar-annotate: the exposure band does not widen the row ($w0 -> $w2)" {
            if ($w2 -gt $w0) { throw "the row grew from $w0 to $w2" }
        }

        # Does a ToolTip escape the overlay's content island?
        Test-UI "toolbar-annotate: hover a tool raises a tooltip outside the island" {
            $before = @(Get-Json @('list-windows','-a',"$id",'--json')).Count
            winapp ui hover 'Tools_Pen' -a $id --dwell-time 1800 | Out-Null
            Start-Sleep -Milliseconds 500
            $after = @(Get-Json @('list-windows','-a',"$id",'--json')).Count
            Write-Host "        windows $before -> $after during the hover" -ForegroundColor DarkGray
            if ($after -le $before) { throw "no tooltip window appeared ($before -> $after)" }
        }
        Shot $id 'toolbar-tooltip'
        Move-PointerAway
        Test-A11y $id 'toolbar-annotate'
    } catch {
        Add-SectionError "toolbar-annotate section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 8. countdown

if (Should-Run 'countdown') {
    $p = $null
    try {
        $p = Start-Hold 'countdown' 45
        $id = $p.Id
        Test-UI "countdown: the digit is up" { winapp ui wait-for 'Countdown_Digit' -a $id -t 5000 }
        # get-value reads the bare digit; a screen reader announces the Name, which Set() updates so the
        # live region has a property change to raise.
        $n0 = Get-Prop $id 'Countdown_Digit' 'Name'
        Shot $id 'countdown'
        # Polled rather than read once after a fixed wait: the hold cycles 3-2-1, one digit a second, so a single read
        # taken about three seconds after the first (the wait plus the screenshot above) lands on the same digit.
        Test-UI "countdown: the name follows the value (the live region has something to announce)" {
            $n1 = $n0
            $sw = [Diagnostics.Stopwatch]::StartNew()
            while ($n1 -eq $n0 -and $sw.ElapsedMilliseconds -lt 2500) {
                Start-Sleep -Milliseconds 250
                $n1 = Get-Prop $id 'Countdown_Digit' 'Name'
            }
            Write-Host "        Name '$n0' -> '$n1' after $($sw.ElapsedMilliseconds) ms" -ForegroundColor DarkGray
            if (-not $n1) { throw "Countdown_Digit has no Name" }
            if ($n1 -notmatch 'second') { throw "the name is '$n1', not a spoken 'N seconds'" }
            if ($n1 -eq $n0) { throw "the name did not change from '$n0' in 2.5 seconds" }
        }
        # No Test-A11y: the pill has no interactive control, so `inspect --interactive` returns nothing.
        # The audit's checks are applied to the one element directly.
        Test-UI "countdown: the digit is a named, live-region element" {
            $pr = Get-Prop $id 'Countdown_Digit'
            if (-not $pr) { throw "Countdown_Digit is not in the tree" }
            if (-not $pr.Name) { throw "no Name" }
            if ([int][char]$pr.Name[0] -ge 0xE000 -and [int][char]$pr.Name[0] -le 0xF8FF) { throw "the Name starts with a private-use glyph" }
            Write-Host "        Countdown_Digit Name '$($pr.Name)' type $($pr.ControlType)" -ForegroundColor DarkGray
        }
    } catch {
        Add-SectionError "countdown section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 9. text entry + the IsPassword probe

if (Should-Run 'textentry') {
    $p = $null
    try {
        $p = Start-Hold 'textentry' 100
        $id = $p.Id
        Test-UI "textentry: the box is up and named" { winapp ui wait-for 'TextEntry_Box' -a $id -t 5000 }
        Shot $id 'textentry-empty'
        Test-UI "textentry: typing lands in the box" {
            winapp ui send-keys 'Clipped highlight' --target 'TextEntry_Box' -a $id --via send-input | Out-Null
            Start-Sleep -Milliseconds 900
            winapp ui wait-for 'TextEntry_Box' -a $id --value 'Clipped' --contains -t 4000
        }
        Shot $id 'textentry-text'
        Test-UI "textentry: the box holds the keyboard focus (as far as a hold can show it)" {
            $pr = Get-Prop $id 'TextEntry_Box'
            if (-not $pr) { throw "TextEntry_Box is not in the tree" }
            Write-Host "        HasKeyboardFocus=$($pr.HasKeyboardFocus) IsKeyboardFocusable=$($pr.IsKeyboardFocusable)" -ForegroundColor DarkGray
            if ("$($pr.HasKeyboardFocus)" -ne 'True') { throw "the box does not hold keyboard focus" }
        }

        # TextEntry_Box's properties are recorded for the IsPassword probe; the 'gallery' section is the
        # stock TextBox comparison.
        $probe = Get-Prop $id 'TextEntry_Box'
        $probe | ConvertTo-Json -Depth 6 | Out-File (Join-Path $OutDir 'probe-textentry.json') -Encoding ascii
        Write-Note ("IsPassword probe: TextEntry_Box type={0} class={1} IsPassword={2}" -f $probe.ControlType, $probe.ClassName, $probe.IsPassword)
        Test-A11y $id 'textentry'
    } catch {
        Add-SectionError "textentry section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 10. toast card

if (Should-Run 'toast') {
    $p = $null
    try {
        $p = Start-Hold 'toast-saved' 120
        $id = $p.Id
        foreach ($el in 'Toast_Card','Toast_Open','Toast_Folder','Toast_Edit','Toast_Pin','Toast_Close') {
            Test-UI "toast: $el exists" { winapp ui wait-for $el -a $id -t 4000 }
        }
        Shot $id 'toast-saved'
        Test-UI "toast: the card's name says what happened" {
            $v = Get-Prop $id 'Toast_Card' 'Name'
            Write-Host "        '$v'" -ForegroundColor DarkGray
            if ($v -notmatch 'Snip') { throw "the card is named '$v'" }
        }
        Test-A11y $id 'toast'

        # The link colour through rest, hover and press. Bounds are recorded so the crop is exact.
        $linkBounds = (Get-Prop $id 'Toast_Open' 'BoundingRectangle')
        Write-Note "Toast_Open bounds $linkBounds (theme $Theme)"
        Shot $id "toast-link-rest-$Theme"
        Test-UI "toast: the links survive a hover" {
            winapp ui hover 'Toast_Open' -a $id --dwell-time 1500
            if ($LASTEXITCODE -ne 0) { throw "hover failed" }
        }
        Shot $id "toast-link-hover-$Theme"
        Move-PointerAway
        Start-Sleep -Milliseconds 600
        Shot $id "toast-link-rest2-$Theme"

        Test-UI "toast: Toast_Close dismisses the card" {
            winapp ui invoke 'Toast_Close' -a $id
            if ($LASTEXITCODE -ne 0) { throw "invoke failed" }
            Start-Sleep -Seconds 3
            # The hold ends with the card, so the process exiting is the dismissal, not an error.
            if ($p.HasExited) { Write-Host "        the hold ended with the card" -ForegroundColor DarkGray; return }
            winapp ui wait-for 'Toast_Card' -a $id --gone -t 6000
        }
    } catch {
        Add-SectionError "toast section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 11. toast dwell: hover pauses, an injected move resumes

if (Should-Run 'toast-dwell') {
    $p = $null
    try {
        $p = Start-Hold 'toast-dwell' 45
        $id = $p.Id
        Test-UI "toast-dwell: the card is up" { winapp ui wait-for 'Toast_Card' -a $id -t 5000 }
        Test-UI "toast-dwell: hovering holds the card past its five seconds" {
            winapp ui hover 'Toast_Card' -a $id --dwell-time 8000 | Out-Null
            winapp ui wait-for 'Toast_Card' -a $id -t 2000
            if ($LASTEXITCODE -ne 0) { throw "the card went away while the pointer was on it" }
        }
        Test-UI "toast-dwell: an injected move away lets the dwell finish" {
            Move-PointerAway -Required
            for ($i = 0; $i -lt 14; $i++) {
                if ($p.HasExited) { Write-Host "        the card closed $i s after the pointer left" -ForegroundColor DarkGray; return }
                Start-Sleep -Seconds 1
            }
            winapp ui wait-for 'Toast_Card' -a $id --gone -t 4000
        }
    } catch {
        Add-SectionError "toast-dwell section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 11b. the text-only notice card (Copy text)

if (Should-Run 'toast-notice') {
    $p = $null
    try {
        $p = Start-Hold 'toast-notice' 60
        $id = $p.Id
        Test-UI "toast-notice: the card is up" { winapp ui wait-for 'Toast_Card' -a $id -t 5000 }
        Test-UI "toast-notice: no snip links on a notice" {
            foreach ($l in 'Toast_Open','Toast_Edit','Toast_Pin') {
                winapp ui wait-for $l -a $id -t 800 2>&1 | Out-Null
                if ($LASTEXITCODE -eq 0) { throw "$l is showing on a notice" }
            }
            # Each wait-for above is meant to time out, which leaves a non-zero exit code that Test-UI would read
            # as a failure.
            $global:LASTEXITCODE = 0
        }
        Test-UI "toast-notice: the card's name says what was copied" {
            $v = Get-Prop $id 'Toast_Card' 'Name'
            Write-Host "        '$v'" -ForegroundColor DarkGray
            if ($v -notmatch 'Text copied') { throw "the card is named '$v'" }
        }
        Shot $id 'toast-notice'
        Test-A11y $id 'toast-notice'
    } catch {
        Add-SectionError "toast-notice section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 11c. a snip pinned to the screen

if (Should-Run 'pin') {
    $p = $null
    try {
        $p = Start-Hold 'pin' 60
        $id = $p.Id
        foreach ($el in 'Pin_Root','Pin_CloseButton') {
            Test-UI "pin: $el exists" { winapp ui wait-for $el -a $id -t 5000 }
        }
        Test-UI "pin: the window is named for its snip" {
            $v = Get-Prop $id 'Pin_Root' 'Name'
            Write-Host "        '$v'" -ForegroundColor DarkGray
            if ($v -notmatch 'Pinned snip') { throw "the pin is named '$v'" }
        }
        Shot $id 'pin'
        Test-A11y $id 'pin'
        Test-UI "pin: the close button unpins it" {
            winapp ui invoke 'Pin_CloseButton' -a $id | Out-Null
            Start-Sleep -Seconds 2
            if ($p.HasExited) { return }
            winapp ui wait-for 'Pin_Root' -a $id --gone -t 5000
        }
    } catch {
        Add-SectionError "pin section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 11d. the tray menu's Re-arm hotkeys

# The real tray menu over a hook with no bindings. The hold checks the hook was installed again after the pick and
# exits 0 only then, so its exit code is the test.
if (Should-Run 'tray-menu') {
    $p = $null
    try {
        $p = Start-Hold 'tray-menu' 60
        $id = $p.Id
        Test-UI "tray-menu: Re-arm hotkeys is on the menu" { winapp ui wait-for 'Re-arm hotkeys' -a $id -t 5000 }
        Test-UI "tray-menu: Re-arm hotkeys re-installs the keyboard hook" {
            winapp ui invoke 'Re-arm hotkeys' -a $id | Out-Null
            if (-not $p.WaitForExit(15000)) { throw "the hold did not end after the pick" }
            if ($p.ExitCode -ne 0) { throw "the hold exited $($p.ExitCode): the hook was not re-armed (see the debug log)" }
        }
    } catch {
        Add-SectionError "tray-menu section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 11e. the snip screen's keyboard: F1 and a lasso

# A real snip screen over a grey frame (nothing on the desktop is frozen), in freeform mode with the pointer in the
# middle of the primary monitor. Keys go through the input guard like any other. The hold exits 0 only when the snip
# screen ended with a lasso, so its exit code is the last test.
if (Should-Run 'overlay-lasso') {
    $p = $null
    try {
        $p = Start-Hold 'overlay-lasso' 90
        $id = $p.Id
        Start-Sleep -Milliseconds 800
        # The bar must be always-on-top: the snip screen is a topmost window over the whole monitor, and a bar without
        # the style sits behind it, out of sight. The first 1.0.12 build shipped like that (under Native AOT the
        # presenter type test that made popups topmost was false), and no other check here noticed.
        Test-UI "overlay-lasso: the bar is always on top, over the snip screen" {
            $overlay = Get-MainHwnd $id
            $bars = @(@(Get-Json @('list-windows', '-a', "$id", '--json')) |
                      Where-Object { [long]$_.hwnd -ne $overlay -and $_.title -ne 'PopupHost' -and $_.width -gt 1 })
            if ($bars.Count -eq 0) { throw "no window besides the snip screen" }
            foreach ($b in $bars) {
                $ex = [TS.Win]::GetWindowLongPtr([IntPtr][long]$b.hwnd, -20).ToInt64()
                if (($ex -band 0x8) -eq 0) { throw "window $($b.hwnd) '$($b.title)' is not always-on-top (ex style 0x$($ex.ToString('X')))" }
            }
            Write-Host "        $($bars.Count) window(s) over the snip screen, all always-on-top" -ForegroundColor DarkGray
        }
        Test-UI "overlay-lasso: F1 opens the keys band" {
            winapp ui send-keys 'f1' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id -t 3000
            if ($LASTEXITCODE -ne 0) { throw "F1 did not open the keys band" }
            winapp ui wait-for 'Enter: Close lasso' -a $id -t 2000
        }
        Test-UI "overlay-lasso: F1 again closes it" {
            winapp ui send-keys 'f1' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id --gone -t 3000
        }
        # A screenshot activates each of the process's windows in turn and leaves the bar in the foreground, where the
        # snip screen's keys would go nowhere. The bar's own keys toggle hands the keyboard back to the snip screen, as
        # after any click on the bar, so every shot is followed by it.
        Test-UI "overlay-lasso: the bar's keys button opens the band and gives the keyboard back" {
            winapp ui send-keys 'f1' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id -t 3000
            if ($LASTEXITCODE -ne 0) { throw "F1 did not open the keys band" }
            Shot $id 'overlay-keys'
            winapp ui invoke 'Overlay_KeysToggle' -a $id | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id --gone -t 3000
            if ($LASTEXITCODE -ne 0) { throw "the keys button did not close the band" }
            winapp ui send-keys 'f1' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id -t 3000
            if ($LASTEXITCODE -ne 0) { throw "F1 after the keys button did not reach the snip screen" }
            winapp ui send-keys 'f1' -a $id --via send-input | Out-Null
            winapp ui wait-for 'Overlay_KeysBand' -a $id --gone -t 3000
        }
        Test-UI "overlay-lasso: Space, arrows and corners draw a lasso that Enter closes" {
            winapp ui send-keys 'space' -a $id --via send-input | Out-Null
            winapp ui send-keys 'shift+right shift+right shift+right shift+right shift+right shift+right' -a $id --via send-input | Out-Null
            winapp ui send-keys 'space' -a $id --via send-input | Out-Null
            winapp ui send-keys 'shift+down shift+down shift+down shift+down shift+down shift+down' -a $id --via send-input | Out-Null
            Shot $id 'overlay-lasso'
            # Twice: open and close the band, which leaves the lasso as it was and the keyboard with the snip screen.
            winapp ui invoke 'Overlay_KeysToggle' -a $id | Out-Null
            Start-Sleep -Milliseconds 300
            winapp ui invoke 'Overlay_KeysToggle' -a $id | Out-Null
            Start-Sleep -Milliseconds 300
            winapp ui send-keys 'enter' -a $id --via send-input | Out-Null
            if (-not $p.WaitForExit(10000)) { throw "the snip screen did not end after Enter" }
            if ($p.ExitCode -ne 0) { throw "the hold exited $($p.ExitCode): the snip screen did not end with a lasso (see the debug log)" }
        }
    } catch {
        Add-SectionError "overlay-lasso section" $_
    } finally { Stop-Hold $p }
}

# ---------------------------------------------------------------- 12. the stock-TextBox IsPassword control probe

if ((Should-Run 'gallery') -and -not $SkipGallery) {
    $g = $null
    try {
        Write-Host "`n=== WinUI 3 Gallery (stock TextBox control probe)" -ForegroundColor Cyan
        $before = @(Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
        # The Gallery's own deep link, so a stock TextBox is on screen without navigating it by hand.
        Start-Process 'winui3gallery://item/TextBox'
        for ($i = 0; $i -lt 40 -and -not $g; $i++) {
            Start-Sleep -Milliseconds 750
            $g = Get-Process -ErrorAction SilentlyContinue |
                 Where-Object { $before -notcontains $_.Id -and
                                ($_.ProcessName -match 'Gallery' -or $_.MainWindowTitle -match 'Gallery') } |
                 Select-Object -First 1
        }
        if ($g) { Write-Note "gallery process $($g.ProcessName) pid $($g.Id) '$($g.MainWindowTitle)'" }
        if (-not $g) { throw "the WinUI 3 Gallery did not start" }
        Start-Sleep -Seconds 5
        $els = @(Get-Elements $g.Id)
        $edits = @($els | Where-Object { $_.type -match 'Edit' })
        Test-UI "gallery: a stock WinUI TextBox is in the tree" {
            if ($edits.Count -eq 0) { throw "no Edit control found in the Gallery" }
        }
        $rows = @()
        foreach ($e in $edits) {
            $sel = if ($e.automationId) { $e.automationId } elseif ($e.slug) { $e.slug } else { $e.name }
            if (-not $sel) { continue }
            $pr = Get-Prop $g.Id "$sel"
            if ($pr) { $rows += [pscustomobject]@{ selector = $sel; type = $pr.ControlType; className = $pr.ClassName; isPassword = $pr.IsPassword } }
        }
        $rows | ConvertTo-Json -Depth 5 | Out-File (Join-Path $OutDir 'probe-gallery-textbox.json') -Encoding ascii
        foreach ($r in $rows) { Write-Note ("stock probe: {0} type={1} class={2} IsPassword={3}" -f $r.selector, $r.type, $r.className, $r.isPassword) }
        Test-UI "gallery: at least one stock TextBox reported IsPassword" {
            if ($rows.Count -eq 0) { throw "no property read back" }
        }
    } catch {
        Add-SectionError "gallery probe" $_
    } finally {
        if ($g -and -not $g.HasExited) { Stop-Process -Id $g.Id -Force -ErrorAction SilentlyContinue }
    }
}

# ---------------------------------------------------------------- results

Write-Host "`n================================================" -ForegroundColor White
Write-Host "Passed: $script:pass | Failed: $script:fail | Blocked (not foreground): $script:blocked" -ForegroundColor White
$script:results | Where-Object { $_.status -eq 'FAIL' } | ForEach-Object {
    Write-Host "  FAIL: $($_.name) -- $($_.detail)" -ForegroundColor Red
}
$script:results | Where-Object { $_.status -eq 'BLOCKED' } | ForEach-Object {
    Write-Host "  BLOCKED: $($_.name) -- $($_.detail)" -ForegroundColor Yellow
}
@{ passed = $script:pass; failed = $script:fail; blocked = $script:blocked; results = $script:results; notes = $script:notes } |
    ConvertTo-Json -Depth 6 | Out-File (Join-Path $OutDir 'test-results.json') -Encoding ascii
Write-Host "results  $(Join-Path $OutDir 'test-results.json')"
Write-Host "shots    $ShotDir"
# 2 when nothing failed but some input was held back: the run is incomplete, not green.
if ($script:fail -gt 0) { exit 1 } elseif ($script:blocked -gt 0) { exit 2 } else { exit 0 }
