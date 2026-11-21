# Pester 5 tests for the recovery pack. They check argument building and the safety rules;
# they never run winfr or install anything.

BeforeAll {
    . "$PSScriptRoot/../actions/recovery.ps1"
}

Describe 'winfr arguments' {
    It 'builds a regular-mode command with filters' {
        $arguments = Get-WinfrArguments -Source 'c' -Destination 'E:\Recovered' -Mode 'regular' -Filter '*.docx; \Users\me\Documents\'
        $arguments | Should -Be @('C:', 'E:\Recovered', '/regular', '/a', '/n', '*.docx', '/n', '\Users\me\Documents\')
    }

    It 'refuses to recover onto the same drive' {
        { Get-WinfrArguments -Source 'C:' -Destination 'C:\Recovered' } | Should -Throw '*different drive*'
    }

    It 'refuses bad drives and modes' {
        { Get-WinfrArguments -Source 'C:\Users' -Destination 'E:\R' } | Should -Throw '*drive letter*'
        { Get-WinfrArguments -Source 'C:' -Destination 'Recovered' } | Should -Throw '*full folder path*'
        { Get-WinfrArguments -Source 'C:' -Destination 'E:\R' -Mode 'segment' } | Should -Throw '*regular or extensive*'
    }
}
