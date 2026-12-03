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
