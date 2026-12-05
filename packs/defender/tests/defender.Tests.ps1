# Pester 5 tests for the defender pack's scripts. Defender is never changed: its cmdlets are mocked.

BeforeAll {
    function Get-MpPreference { }
    function Add-MpPreference { param([string[]] $ExclusionPath) }
    function Remove-MpPreference { param([string[]] $ExclusionPath) }
    . "$PSScriptRoot/../actions/defender.ps1"
}

Describe 'Finding an exclusion' {
    It 'matches without the trailing backslash and ignoring case' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @('C:\Code\') } }
        Find-Exclusion -Path 'c:\code' | Should -Be 'C:\Code\'
    }

    It 'refuses to guess when the exclusions can''t be read' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @('N/A: Must be an administrator to view exclusions') } }
        { Get-Exclusions } | Should -Throw '*administrator*'
    }
}

Describe 'Adding and removing' {
    BeforeEach {
        $script:folder = Join-Path $TestDrive 'build'
        New-Item -ItemType Directory -Path $script:folder -Force | Out-Null
    }

    It 'excludes only an existing folder' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @() } }
        CanExclude -Path $script:folder | Should -BeTrue
        { CanExclude -Path (Join-Path $TestDrive 'missing') } | Should -Throw "*isn't a folder*"
    }

    It 'adds the folder''s full path, and checks it''s there' {
        Mock Add-MpPreference { }
        AddExclusion -Path $script:folder
        Should -Invoke Add-MpPreference -Times 1 -ParameterFilter { $ExclusionPath -eq (Resolve-Path $script:folder).Path }
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @((Resolve-Path $script:folder).Path) } }
        TestExcluded -Path $script:folder | Should -BeTrue
    }

    It 'saves whether it was excluded, and as what' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @("$((Resolve-Path $script:folder).Path)\") } }
        $saved = GetExclusion -Path $script:folder
        $saved.excluded | Should -BeTrue
        $saved.as | Should -Be "$((Resolve-Path $script:folder).Path)\"
    }

    It 'refuses to remove what isn''t excluded, before anything runs' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @() } }
        { CanRemove -Path 'C:\Nothing' } | Should -Throw "*isn't excluded*"
    }

    It 'removes the exclusion as Defender wrote it, and checks it''s gone' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @('C:\Code\') } }
        Mock Remove-MpPreference { }
        RemoveExclusion -Path 'C:\Code'
        Should -Invoke Remove-MpPreference -Times 1 -ParameterFilter { $ExclusionPath -eq 'C:\Code\' }
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @() } }
        TestNotExcluded -Path 'C:\Code' | Should -BeTrue
    }
}

Describe 'Undo' {
    It 'removes an exclusion that wasn''t there before' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @('C:\Code') } }
        Mock Remove-MpPreference { }
        RestoreExclusion -Captured @{ path = 'C:\Code'; excluded = $false; as = '' }
        Should -Invoke Remove-MpPreference -Times 1 -ParameterFilter { $ExclusionPath -eq 'C:\Code' }
    }

    It 'puts back one that was, as it was written' {
        Mock Get-MpPreference { [pscustomobject] @{ ExclusionPath = @() } }
        Mock Add-MpPreference { }
        RestoreExclusion -Captured @{ path = 'C:\Code'; excluded = $true; as = 'C:\Code\' }
        Should -Invoke Add-MpPreference -Times 1 -ParameterFilter { $ExclusionPath -eq 'C:\Code\' }
    }
}

Describe 'Real-time protection off for a while' {
    BeforeAll {
        function Get-MpComputerStatus { }
        function Set-MpPreference { param([bool] $DisableRealtimeMonitoring) }
    }

    BeforeEach {
        Mock Get-ScheduledTask { }
        Mock Get-MpComputerStatus { [pscustomobject] @{ AMRunningMode = 'Normal'; RealTimeProtectionEnabled = $true; IsTamperProtected = $false } }
    }

    It 'refuses while Tamper Protection is on, saying how to turn it off' {
        Mock Get-MpComputerStatus { [pscustomobject] @{ AMRunningMode = 'Normal'; RealTimeProtectionEnabled = $true; IsTamperProtected = $true } }
        { CanPauseRealtime -Minutes 30 } | Should -Throw '*Windows Security > Virus & threat protection*'
    }

    It 'refuses when another antivirus is active' {
        Mock Get-MpComputerStatus { [pscustomobject] @{ AMRunningMode = 'Passive Mode'; RealTimeProtectionEnabled = $false; IsTamperProtected = $false } }
        { CanPauseRealtime -Minutes 30 } | Should -Throw "*isn't the active antivirus*"
    }

    It 'says an earlier pause is still running, rather than just that protection is off' {
        Mock Get-ScheduledTask { [pscustomobject] @{ TaskName = 'x' } }
        Mock Get-MpComputerStatus { [pscustomobject] @{ AMRunningMode = 'Normal'; RealTimeProtectionEnabled = $false; IsTamperProtected = $false } }
        { CanPauseRealtime -Minutes 30 } | Should -Throw '*earlier pause is still running*'
    }

    It 'saves whether it was off before' {
        Mock Get-MpPreference { [pscustomobject] @{ DisableRealtimeMonitoring = $false } }
        (GetRealtime).disabled | Should -BeFalse
    }

    It 'verifies it is off and the task that turns it back on is there' {
        Mock Get-MpPreference { [pscustomobject] @{ DisableRealtimeMonitoring = $true } }
        Mock Get-ScheduledTask { [pscustomobject] @{ TaskName = 'x' } }
        TestRealtimePaused | Should -BeTrue
        Mock Get-ScheduledTask { }
        { TestRealtimePaused } | Should -Throw "*isn't there*"
        Mock Get-MpPreference { [pscustomobject] @{ DisableRealtimeMonitoring = $false } }
        { TestRealtimePaused } | Should -Throw "*didn't turn off*"
    }

    It 'registers the task that turns it back on before turning it off' {
        $script:order = @()
        Mock Register-ScheduledTask { $script:order += 'task' }
        Mock Set-MpPreference { $script:order += "off=$DisableRealtimeMonitoring" }
        PauseRealtime -Minutes 30
        $script:order | Should -Be @('task', 'off=True')
        Should -Invoke Register-ScheduledTask -Times 1 -ParameterFilter {
            $Principal.UserId -in @('S-1-5-18', 'SYSTEM') -and $Action.Arguments -like '*$ErrorActionPreference = ''Stop'';*Set-MpPreference -DisableRealtimeMonitoring $false*Unregister-ScheduledTask*' -and @($Trigger).Count -eq 2
        }
    }

    It 'undo turns it back on and removes the task' {
        Mock Get-ScheduledTask { [pscustomobject] @{ TaskName = 'x' } }
        Mock Set-MpPreference { }
        Mock Unregister-ScheduledTask { }
        RestoreRealtime -Captured @{ disabled = $false }
        Should -Invoke Set-MpPreference -Times 1 -ParameterFilter { $DisableRealtimeMonitoring -eq $false }
        Should -Invoke Unregister-ScheduledTask -Times 1
    }
}
