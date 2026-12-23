# Pester 5 tests for the keyboard pack's checks. Nothing is changed; the engine tests run the actions.

BeforeAll {
    . "$PSScriptRoot/../actions/keyboard.ps1"
}

Describe 'Finding a keyboard' {
    BeforeEach {
        Mock GetLayouts { @{ languages = @(@{ tag = 'en-GB'; layouts = @('0809:00000809') }, @{ tag = 'fr-FR'; layouts = @('040C:0000040C', '0409:00000409') }) } }
    }

    It 'finds a keyboard under any language or a named one' {
        Find-Layout -Language '' -Layout '0409:00000409' | Should -BeTrue
        Find-Layout -Language 'en-GB' -Layout '0409:00000409' | Should -BeFalse
    }

    It 'finds a language with any keyboard' {
        Find-Layout -Language 'fr-FR' -Layout '' | Should -BeTrue
        Find-Layout -Language 'de-DE' -Layout '' | Should -BeFalse
    }

    It 'finds a language that Windows renamed' {
        Mock GetLayouts { @{ languages = @(@{ tag = 'ja'; layouts = @() }, @{ tag = 'zh-Hans-CN'; layouts = @() }, @{ tag = 'sr-Latn-RS'; layouts = @() }) } }
        Find-Layout -Language 'ja-JP' -Layout '' | Should -BeTrue
        Find-Layout -Language 'zh-CN' -Layout '' | Should -BeTrue
        Find-Layout -Language 'zh-TW' -Layout '' | Should -BeFalse
        Find-Layout -Language 'sr-Cyrl-RS' -Layout '' | Should -BeFalse
    }
}
