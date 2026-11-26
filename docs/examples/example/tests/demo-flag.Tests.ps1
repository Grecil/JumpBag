# Pester 5 tests for example.demo-flag.set: apply, verify and rollback.
# Run with: Invoke-Pester -Path packs/example

BeforeAll {
    . "$PSScriptRoot/../actions/demo-flag.ps1"

    $KeyPath = 'HKCU:\Software\JumpBagPlaceholder\Demo'

    # Mirrors what the engine's registry_value capture provider saves, so the functions can be tested alone.
    function Get-DemoCapture {
        $keyExists = Test-Path -Path $KeyPath
        $property = if ($keyExists) { Get-ItemProperty -Path $KeyPath -Name 'Flag' -ErrorAction SilentlyContinue }
        @{
            KeyExists   = $keyExists
            ValueExists = $null -ne $property
            Value       = $property.Flag
        }
    }

    function Remove-DemoKey {
        if (Test-Path -Path $KeyPath) {
            Remove-Item -Path $KeyPath -Recurse -Force
        }
    }
}

Describe 'example.demo-flag.set' {
    BeforeEach { Remove-DemoKey }
    AfterAll { Remove-DemoKey }

    It 'sets the flag (apply + verify)' {
        Apply -Value 'on'
        (Get-ItemProperty -Path $KeyPath -Name 'Flag').Flag | Should -Be 'on'
    }

    It 'removes the key again when it did not exist before' {
        $captured = Get-DemoCapture
        Apply -Value 'on'
        Rollback -Captured $captured
        Test-Path -Path $KeyPath | Should -BeFalse
    }

    It 'restores the previous value' {
        New-Item -Path $KeyPath -Force | Out-Null
        Set-ItemProperty -Path $KeyPath -Name 'Flag' -Value 'old'

        $captured = Get-DemoCapture
        Apply -Value 'new'
        Rollback -Captured $captured

        (Get-ItemProperty -Path $KeyPath -Name 'Flag').Flag | Should -Be 'old'
    }
}
