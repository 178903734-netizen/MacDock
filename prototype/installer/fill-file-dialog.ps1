# 给"打开文件"对话框直接填路径并点确定（SendKeys 会被对话框吞字符，这里用 Win32 消息）
# 用法：fill-file-dialog.ps1 -Proc MacDockPrototype -Path "C:\xxx.png"
param(
    [Parameter(Mandatory=$true)][string]$Proc,
    [Parameter(Mandatory=$true)][string]$Path
)

Add-Type -Namespace F -Name W -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lp);
[DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lp);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int max);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int max);
[DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
[DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
[DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
public delegate bool EnumProc(IntPtr h, IntPtr lp);
"@

function Get-Cls([IntPtr]$h) {
    $sb = New-Object System.Text.StringBuilder 256
    [void][F.W]::GetClassName($h, $sb, 256)
    return $sb.ToString()
}
function Get-Txt([IntPtr]$h) {
    $len = [F.W]::GetWindowTextLength($h)
    if ($len -le 0) { return "" }
    $sb = New-Object System.Text.StringBuilder ($len + 2)
    [void][F.W]::GetWindowText($h, $sb, $sb.Capacity)
    return $sb.ToString()
}

$pids = @(Get-Process -Name $Proc -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
if ($pids.Count -eq 0) { Write-Output "PROC-NOT-FOUND"; exit 1 }

$script:dialog = [IntPtr]::Zero
$topCb = [F.W+EnumProc]{
    param($h, $l)
    $pid2 = 0
    [void][F.W]::GetWindowThreadProcessId($h, [ref]$pid2)
    if (($pids -contains $pid2) -and (Get-Cls $h) -eq "#32770") { $script:dialog = $h; return $false }
    return $true
}
[void][F.W]::EnumWindows($topCb, [IntPtr]::Zero)
if ($script:dialog -eq [IntPtr]::Zero) { Write-Output "DIALOG-NOT-FOUND"; exit 1 }

$script:kids = @()
$childCb = [F.W+EnumProc]{
    param($h, $l)
    $script:kids += [pscustomobject]@{ H = $h; Cls = (Get-Cls $h); Txt = (Get-Txt $h) }
    return $true
}
[void][F.W]::EnumChildWindows($script:dialog, $childCb, [IntPtr]::Zero)

# 文件名输入框：ComboBox 里的 Edit（搜索框的父级是 toolbar，不选它）
$edit = $script:kids | Where-Object { $_.Cls -eq "Edit" -and (Get-Cls ([F.W]::GetParent($_.H))) -eq "ComboBox" } | Select-Object -First 1
if (-not $edit) { Write-Output "EDIT-NOT-FOUND"; exit 1 }

$WM_SETTEXT = 0x000C
[void][F.W]::SendMessage($edit.H, $WM_SETTEXT, [IntPtr]::Zero, $Path)
Start-Sleep -Milliseconds 250

$btn = $script:kids | Where-Object { $_.Cls -eq "Button" -and ($_.Txt -like "打开*" -or $_.Txt -like "Open*") } | Select-Object -First 1
if (-not $btn) { Write-Output "BUTTON-NOT-FOUND"; exit 1 }
[void][F.W]::SendMessage($btn.H, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
Write-Output ("FILLED " + $Path)
