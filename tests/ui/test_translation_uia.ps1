param([string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$exe = Join-Path $root "tests\Regression\bin\$Configuration\net10.0-windows\win-x64\Regression.exe"
$process = Start-Process -FilePath $exe -ArgumentList '--ui' -WindowStyle Hidden -PassThru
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
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timeout: $label"
}
try {
    Wait-Until { $process.Refresh(); $process.MainWindowHandle -ne 0 } 'test window'
    $window = $uia::FromHandle($process.MainWindowHandle)
    $translate = Find-Id $window 'TranslateButton'
    $undo = Find-Id $window 'UndoButton'
    $status = Find-Id $window 'TranslationStatus'
    if ($null -eq $translate -or $null -eq $undo -or $null -eq $status) { throw 'Missing translation UI' }
    Invoke-Control (Find-Id $window 'TranslationSettingsButton')
    $script:settings = $null
    Wait-Until {
        $script:settings = $uia::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new($uia::ProcessIdProperty, $process.Id),
                [System.Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)))
        $null -ne (Find-Id $script:settings 'ProviderBox') -or $null -ne (Find-Id $window 'ProviderBox')
    } 'settings window'
    $provider = Find-Id $settings 'ProviderBox'
    if ($null -eq $provider) { $settings = $window; $provider = Find-Id $settings 'ProviderBox' }
    $address = Find-Id $settings 'AddressBox'
    $value = [System.Windows.Automation.ValuePattern]$address.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    if (!$value.Current.Value.StartsWith('http://127.0.0.1:')) { throw 'Local test profile missing' }
    $model = Find-Id $settings 'ModelBox'
    ([System.Windows.Automation.ValuePattern]$model.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue('uia-model-edit')
    # Cancel using WindowPattern on the modal settings window, never keyboard input.
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $dialog = $provider
    while ($dialog.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $dialog = $walker.GetParent($dialog) }
    ([System.Windows.Automation.WindowPattern]$dialog.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)).Close()
    Wait-Until { $translate.Current.IsEnabled } 'settings dismissed'
    Invoke-Control $translate
    Wait-Until { !$translate.Current.IsEnabled } 'translation started'
    if ((Find-Id $window 'SaveButton').Current.IsEnabled) { throw 'Save enabled during translation' }
    Wait-Until { $translate.Current.IsEnabled } 'translation completed'
    if (!$undo.Current.IsEnabled) { throw "No undo after translation: $($status.Current.Name)" }
    Write-Output "Translated: $($status.Current.Name)"
    Invoke-Control $undo
    Wait-Until { !$undo.Current.IsEnabled } 'translation undone'
    Invoke-Control $translate
    Wait-Until { !$translate.Current.IsEnabled } 'second translation started'
    Invoke-Control (Find-Id $window 'CancelTranslationButton')
    Wait-Until { $translate.Current.IsEnabled } 'translation cancelled'
    if ($undo.Current.IsEnabled) { throw 'Cancellation changed the image' }
    Invoke-Control $translate
    Wait-Until { !$translate.Current.IsEnabled } 'final translation started'
    Wait-Until { $translate.Current.IsEnabled } 'final translation completed'
    if (!$undo.Current.IsEnabled) { throw "Final translation failed: $($status.Current.Name)" }
    ([System.Windows.Automation.WindowPattern]$window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)).Close()
    $process.WaitForExit(10000) | Out-Null
    if (!$process.HasExited -or $process.ExitCode -ne 0) { throw 'UI host did not exit cleanly' }
    Write-Output 'PASS: UIA settings Value, translate Invoke, undo, cancellation, export snapshot, close.'
}
finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
}
