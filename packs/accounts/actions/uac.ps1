# User Account Control's level: the two values Control Panel's slider sets. EnableLUA (UAC itself) is never touched.

$UacKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'

# Level -> ConsentPromptBehaviorAdmin, PromptOnSecureDesktop (as Control Panel writes them).
$UacLevels = @{
    'always'  = @(2, 1)
    'default' = @(5, 1)
    'no-dim'  = @(5, 0)
    'never'   = @(0, 0)
}

function GetUac {
    param([string] $Key = $UacKey)
    $now = Get-ItemProperty -LiteralPath $Key -ErrorAction SilentlyContinue
    return @{ consent = $now.ConsentPromptBehaviorAdmin; secureDesktop = $now.PromptOnSecureDesktop }
}

function SetUac {
    param([string] $Level, [string] $Key = $UacKey)
    if (-not $UacLevels.ContainsKey($Level)) { throw "'$Level' isn't a UAC level: always, default, no-dim or never." }
    $values = $UacLevels[$Level]
    Set-ItemProperty -LiteralPath $Key -Name ConsentPromptBehaviorAdmin -Type DWord -Value $values[0]
    Set-ItemProperty -LiteralPath $Key -Name PromptOnSecureDesktop -Type DWord -Value $values[1]
}

function TestUac {
    param([string] $Level, [string] $Key = $UacKey)
    $now = GetUac -Key $Key
    $values = $UacLevels[$Level]
    if ($now.consent -ne $values[0] -or $now.secureDesktop -ne $values[1]) { throw "UAC is at $($now.consent)/$($now.secureDesktop), not $Level." }
    return $true
}

function RestoreUac {
    param($Captured, [string] $Key = $UacKey)
    foreach ($pair in @(@('ConsentPromptBehaviorAdmin', $Captured.consent), @('PromptOnSecureDesktop', $Captured.secureDesktop))) {
        if ($null -eq $pair[1]) { Remove-ItemProperty -LiteralPath $Key -Name $pair[0] -ErrorAction SilentlyContinue }
        else { Set-ItemProperty -LiteralPath $Key -Name $pair[0] -Type DWord -Value ([int] $pair[1]) }
    }
}
