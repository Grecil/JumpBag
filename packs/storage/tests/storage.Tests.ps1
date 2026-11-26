# Pester 5 tests for the storage pack. Temp cleanup runs against a scratch folder shaped
# like a real temp folder. The Recycle Bin is never emptied in tests.

BeforeAll {
    . "$PSScriptRoot/../actions/storage.ps1"
}

Describe 'storage.temp.clear' {
    BeforeEach {
        $root = Join-Path ([IO.Path]::GetTempPath()) ("jumpbag-storage-test-" + [guid]::NewGuid().ToString('N'))
        $Temp = Join-Path $root 'AppData\Local\Temp'
        New-Item -ItemType Directory -Path (Join-Path $Temp 'old-folder') -Force | Out-Null

        $old = Join-Path $Temp 'old-folder\old.tmp'
        $new = Join-Path $Temp 'new.tmp'
        Set-Content -Path $old -Value 'old'
        Set-Content -Path $new -Value 'new'
        (Get-Item $old).LastWriteTime = (Get-Date).AddDays(-3)
    }

    AfterEach { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

    It 'deletes old files and empty folders, keeps recent files' {
        $result = ClearUserTemp -Older_Than_Hours 24 -Path $Temp
        Test-Path $old | Should -BeFalse
        Test-Path (Join-Path $Temp 'old-folder') | Should -BeFalse
        Test-Path $new | Should -BeTrue
        $result.filesDeleted | Should -Be 1
    }

    It 'refuses folders that are not a user temp folder' {
        { ClearUserTemp -Path $root } | Should -Throw '*not a user temp folder*'
        { ClearUserTemp -Path 'C:\' } | Should -Throw
    }
}
