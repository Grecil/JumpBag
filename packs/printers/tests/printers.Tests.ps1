# Pester 5 tests for the printers pack's pure helpers.

BeforeAll {
    . "$PSScriptRoot/../actions/printers.ps1"
}

Describe 'WQL strings' {
    It 'escapes network printer names and quotes' {
        ConvertTo-WqlString -Text '\\server\HP LaserJet' | Should -Be '\\\\server\\HP LaserJet'
        ConvertTo-WqlString -Text "Bob's printer" | Should -Be "Bob\'s printer"
    }
}
