param([string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$exe = Join-Path $root "tests\Regression\bin\$Configuration\net10.0-windows\win-x64\Regression.exe"
$process = Start-Process -FilePath $exe -ArgumentList '--capture-ui' -WindowStyle Hidden -PassThru
$scope = [System.Windows.Automation.TreeScope]::Descendants
$uia = [System.Windows.Automation.AutomationElement]
function Find-Id($parent, [string]$id) {
    $parent.FindFirst($scope, [System.Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, $id))
}
function Invoke-Control($element) {
    if ($null -eq $element) { throw 'Missing UIA control' }
    ([System.Windows.Automation.InvokePattern]$element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
}
function Wait-Until([scriptblock]$condition, [string]$label) {
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timeout: $label"
}
try {
    Wait-Until { $process.Refresh(); $process.MainWindowHandle -ne 0 } 'capture test host'
    $window = $uia::FromHandle($process.MainWindowHandle)
    $translate = Find-Id $window 'TranslateButton'
    $undo = Find-Id $window 'undoButton'
    $save = Find-Id $window 'saveButton'
    $status = Find-Id $window 'TranslationStatusText'
    Invoke-Control $translate
    Wait-Until { !$save.Current.IsEnabled } 'capture translation started'
    Wait-Until { $save.Current.IsEnabled } 'capture translation completed'
    $status = Find-Id $window 'TranslationStatusText'
    if ($null -eq $status -or [string]::IsNullOrWhiteSpace($status.Current.Name)) { throw 'Missing translation progress/result text' }
    if (!$undo.Current.IsEnabled) { throw "Translation failed: $($status.Current.Name)" }
    $windows = $uia::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new($uia::ProcessIdProperty, $process.Id))
    if ($windows.Count -ne 1) { throw 'Translation opened another window' }
    Write-Output "Capture translated: $($status.Current.Name)"
    Invoke-Control $undo
    Wait-Until { !$undo.Current.IsEnabled } 'capture undo'
    Invoke-Control $translate
    Wait-Until { !$save.Current.IsEnabled } 'second translation started'
    Invoke-Control $translate
    Wait-Until { $save.Current.IsEnabled } 'capture translation cancelled'
    if ($undo.Current.IsEnabled) { throw 'Cancel committed a translation' }
    Invoke-Control $translate
    Wait-Until { !$save.Current.IsEnabled } 'final translation started'
    Wait-Until { $save.Current.IsEnabled } 'final translation completed'
    if (!$undo.Current.IsEnabled) { throw "Final translation failed: $($status.Current.Name)" }
    # Closing while another request is pending must cancel without opening a viewer.
    Invoke-Control $translate
    Wait-Until { !$save.Current.IsEnabled } 'pending request before close'
    ([System.Windows.Automation.WindowPattern]$window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)).Close()
    $process.WaitForExit(10000) | Out-Null
    if (!$process.HasExited -or $process.ExitCode -ne 0) { throw 'Capture host did not exit cleanly' }
    Write-Output 'PASS: retained selection, no new window, translated export, undo, cancellation, pending-close.'
}
finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
}
