# Printers: stuck queues and the default printer, through Windows' print and CIM cmdlets.

function ConvertTo-WqlString {
    param([string] $Text)
    return $Text.Replace('\', '\\').Replace("'", "\'")
}

function Get-TargetPrinters {
    param([string] $Printer)
    if ($Printer) {
        $found = @(Get-Printer -Name $Printer -ErrorAction SilentlyContinue)
        if ($found.Count -eq 0) { throw "No printer is named '$Printer'. Use the name get_printers shows." }
        return , $found
    }
    return , @(Get-Printer)
}

function ClearQueue {
    param([string] $Printer)

    $printers = Get-TargetPrinters -Printer $Printer
    $removed = 0
    foreach ($p in $printers) {
        foreach ($job in @(Get-PrintJob -PrinterName $p.Name -ErrorAction SilentlyContinue)) {
            Remove-PrintJob -InputObject $job -ErrorAction SilentlyContinue
            $removed++
        }
    }

    # Jobs stuck "deleting" only go away when the spooler restarts.
    $left = @($printers | ForEach-Object { Get-PrintJob -PrinterName $_.Name -ErrorAction SilentlyContinue })
    if ($left.Count -gt 0) {
        Restart-Service -Name Spooler -Force
        Start-Sleep -Seconds 3
        foreach ($job in @($printers | ForEach-Object { Get-PrintJob -PrinterName $_.Name -ErrorAction SilentlyContinue })) {
            Remove-PrintJob -InputObject $job -ErrorAction SilentlyContinue
        }
    }
    return @{ removed = $removed; spoolerRestarted = ($left.Count -gt 0) }
}

function TestQueueEmpty {
    param([string] $Printer)
    $printers = Get-TargetPrinters -Printer $Printer
    $left = @($printers | ForEach-Object { Get-PrintJob -PrinterName $_.Name -ErrorAction SilentlyContinue })
    if ($left.Count -gt 0) { throw "$($left.Count) job(s) are still queued. Turning the printer off and on, then restarting the PC, clears the rest." }
    return $true
}

function GetDefaultPrinter {
    $default = @(Get-CimInstance -ClassName Win32_Printer -Filter 'Default = TRUE')
    $legacy = (Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -ErrorAction SilentlyContinue).LegacyDefaultPrinterMode
    return @{
        printer = if ($default.Count -gt 0) { "$($default[0].Name)" } else { '' }
        windowsManages = if ($null -eq $legacy) { -1 } else { [int] $legacy }
    }
}

function Set-Default {
    param([string] $Name)
    $target = @(Get-CimInstance -ClassName Win32_Printer -Filter "Name = '$(ConvertTo-WqlString $Name)'")
    if ($target.Count -eq 0) { throw "No printer is named '$Name'." }
    $result = Invoke-CimMethod -InputObject $target[0] -MethodName SetDefaultPrinter
    if ($result.ReturnValue -ne 0) { throw "Windows refused to make '$Name' the default (code $($result.ReturnValue))." }
}

function CanSetDefault {
    param([string] $Printer)
    $null = Get-TargetPrinters -Printer $Printer
    return $true
}

function SetDefault {
    param([string] $Printer)
    # Otherwise Windows switches the default to the last printer used in this location.
    Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -Name LegacyDefaultPrinterMode -Value 1 -Type DWord
    Set-Default -Name $Printer
}

function TestDefault {
    param([string] $Printer)
    return (GetDefaultPrinter).printer -eq $Printer
}

function RestoreDefault {
    param([hashtable] $Captured)
    if ($Captured.windowsManages -lt 0) {
        Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -Name LegacyDefaultPrinterMode -ErrorAction SilentlyContinue
    }
    else {
        Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -Name LegacyDefaultPrinterMode -Value $Captured.windowsManages -Type DWord
    }
    if ($Captured.printer) { Set-Default -Name $Captured.printer }
}
