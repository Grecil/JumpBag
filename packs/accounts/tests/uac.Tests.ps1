# Pester 5 tests for the UAC level. Nothing real is changed: every function is handed Pester's throwaway
# TestRegistry key explicitly.

BeforeAll {
    . "$PSScriptRoot/../actions/uac.ps1"
}

Describe 'The UAC level' {
    BeforeEach {
        $script:key = 'TestRegistry:\System'
        New-Item -Path $script:key -Force | Out-Null
        Set-ItemProperty -LiteralPath $script:key -Name ConsentPromptBehaviorAdmin -Type DWord -Value 5
        Set-ItemProperty -LiteralPath $script:key -Name PromptOnSecureDesktop -Type DWord -Value 1
    }

    It 'writes each level as Control Panel does' -ForEach @(
        @{ Level = 'always'; Consent = 2; Secure = 1 }
        @{ Level = 'default'; Consent = 5; Secure = 1 }
        @{ Level = 'no-dim'; Consent = 5; Secure = 0 }
        @{ Level = 'never'; Consent = 0; Secure = 0 }
    ) {
        SetUac -Level $Level -Key $script:key
        (Get-ItemProperty -LiteralPath $script:key).ConsentPromptBehaviorAdmin | Should -Be $Consent
        (Get-ItemProperty -LiteralPath $script:key).PromptOnSecureDesktop | Should -Be $Secure
        TestUac -Level $Level -Key $script:key | Should -BeTrue
    }

    It 'never touches EnableLUA' {
        Set-ItemProperty -LiteralPath $script:key -Name EnableLUA -Type DWord -Value 1
        SetUac -Level 'never' -Key $script:key
        (Get-ItemProperty -LiteralPath $script:key).EnableLUA | Should -Be 1
    }

    It 'puts the old level back, and removes values that weren''t set' {
        $saved = GetUac -Key $script:key
        SetUac -Level 'never' -Key $script:key
        RestoreUac -Captured $saved -Key $script:key
        TestUac -Level 'default' -Key $script:key | Should -BeTrue

        Remove-ItemProperty -LiteralPath $script:key -Name PromptOnSecureDesktop
        $unset = GetUac -Key $script:key
        SetUac -Level 'always' -Key $script:key
        RestoreUac -Captured $unset -Key $script:key
        (Get-Item -LiteralPath $script:key).GetValueNames() | Should -Not -Contain 'PromptOnSecureDesktop'
    }

    It 'refuses a level that isn''t one' {
        { SetUac -Level 'off' -Key $script:key } | Should -Throw '*isn''t a UAC level*'
    }
}
