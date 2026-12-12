@{
    Severity     = @('Error', 'Warning')
    ExcludeRules = @(
        # Interactive CLI / test runner scripts intentionally print with Write-Host.
        'PSAvoidUsingWriteHost'
        # Internal helper scripts are not published PowerShell module cmdlets.
        'PSUseShouldProcessForStateChangingFunctions'
        'PSUseSingularNouns'
    )
    Rules        = @{
        # Scripts must remain compatible with both Windows PowerShell 5.1 and PowerShell 7+.
        PSUseCompatibleSyntax = @{
            Enable         = $true
            TargetVersions = @('5.1', '7.0')
        }
    }
}
