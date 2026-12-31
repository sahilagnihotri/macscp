#requires -Version 7
<#
.SYNOPSIS
  Works the windows of one program from outside, for scripts/test-installer.ps1, which starts it on the same hidden desktop.
  Never uses the mouse or the keyboard. Finds things only in windows of the process with this id.
.EXAMPLE
  drive.ps1 -Id 123 -Out result.txt -Do 'put Host 127.0.0.1', 'click Login', 'text QueueSummary'
  Steps: put ID TEXT, click ID, pick LIST NAME, wait ID, gone ID, text ID. The words after "text" are written to the file.
  With -Do as one string, the steps are separated by a vertical bar.
#>
param([int]$Id, [string]$Out, [string[]]$Do, [int]$Seconds = 60)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$all = [Windows.Automation.TreeScope]
function Condition($property, $value) { [Windows.Automation.PropertyCondition]::new($property, $value) }
$mine = Condition ([Windows.Automation.AutomationElement]::ProcessIdProperty) $Id
function Look([string]$name) {
    foreach ($w in [Windows.Automation.AutomationElement]::RootElement.FindAll($all::Children, $mine)) {
        $e = $w.FindFirst($all::Subtree, (Condition ([Windows.Automation.AutomationElement]::AutomationIdProperty) $name))
        if ($e) { return $e }
    }
}
# With -Again, any error counts as "not yet". Only for what can be done twice: a click may already have worked.
function Until([scriptblock]$done, [string]$what, [switch]$Again) {
    for ($end = (Get-Date).AddSeconds($Seconds); ; Start-Sleep -Milliseconds 60) {
        try { $r = & $done; if ($r) { return $r } } catch [Windows.Automation.ElementNotAvailableException] { } catch { if (-not $Again) { throw } }   # It was redrawn meanwhile.
        if ((Get-Date) -gt $end) {
            $seen = [Windows.Automation.AutomationElement]::RootElement.FindAll($all::Children, $mine) | ForEach-Object { $_.FindAll($all::Subtree, [Windows.Automation.Condition]::TrueCondition) } | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -First 60
            throw "Waited in vain for $what. Seen: $($seen -join ' / ')"
        }
    }
}
$lines = @()
try {
    foreach ($step in $Do -split '\|') {
        $verb, $name, $rest = $step.Trim() -split ' ', 3
        switch ($verb) {
            'put' { Until -Again { (Look $name).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($rest); $true } $name | Out-Null }
            'click' { (Until { $e = Look $name; if ($e -and $e.Current.IsEnabled) { $e } } "$name to be enabled").GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
            'pick' {
                Until -Again {
                    (Look $name).FindFirst($all::Children, (Condition ([Windows.Automation.AutomationElement]::NameProperty) $rest)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
                    $true
                } "$rest in $name" | Out-Null
            }
            'wait' { Until { Look $name } $name | Out-Null }
            'gone' { Until { -not (Look $name) } "$name to go away" | Out-Null }
            'text' { $lines += (Until { Look $name } $name).Current.Name }
            default { throw "Unknown step: $step" }
        }
    }
}
catch { $lines += "$_"; [IO.File]::WriteAllLines($Out, [string[]]$lines); exit 1 }
[IO.File]::WriteAllLines($Out, [string[]]$lines)
