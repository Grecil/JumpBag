# Pester 5 tests for the storage pack. Temp cleanup runs against a scratch folder shaped
# like a real temp folder. The Recycle Bin is never emptied in tests.

BeforeAll {
    . "$PSScriptRoot/../actions/storage.ps1"
}

Describe 'storage.temp.clear' {
    BeforeEach {
        # Each action runs in its own session, so each test starts without an earlier clear's notes.
        $script:ClearCutoffUtc = $null; $script:HeldFiles = @{}
        $root = Join-Path ([IO.Path]::GetTempPath()) ("jumpbag-storage-test-" + [guid]::NewGuid().ToString('N'))
        $Temp = Join-Path $root 'AppData\Local\Temp'
        New-Item -ItemType Directory -Path (Join-Path $Temp 'old-folder') -Force | Out-Null

        $old = Join-Path $Temp 'old-folder\old.tmp'
        $new = Join-Path $Temp 'new.tmp'
        Set-Content -Path $old -Value 'old'
        Set-Content -Path $new -Value 'new'
        (Get-Item $old).CreationTime = (Get-Date).AddDays(-3)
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

    It 'keeps a newly unpacked file that preserves an old modified date' {
        $unpacked = Join-Path $Temp 'unpacked.tmp'
        Set-Content -LiteralPath $unpacked -Value 'fresh'
        (Get-Item -LiteralPath $unpacked).LastWriteTime = (Get-Date).AddDays(-5)
        $result = ClearUserTemp -Older_Than_Hours 24 -Path $Temp
        Test-Path -LiteralPath $unpacked | Should -BeTrue
        $result.filesDeleted | Should -Be 1
    }

    It 'keeps a recently modified file that has an old creation date' {
        $edited = Join-Path $Temp 'edited.tmp'
        Set-Content -LiteralPath $edited -Value 'fresh'
        (Get-Item -LiteralPath $edited).CreationTime = (Get-Date).AddDays(-5)
        $result = ClearUserTemp -Older_Than_Hours 24 -Path $Temp
        Test-Path -LiteralPath $edited | Should -BeTrue
        $result.filesDeleted | Should -Be 1
    }

    It 'verify looks only at files old enough to go' {
        { TestTempCleared -Older_Than_Hours 24 -Path $Temp } | Should -Throw '*old.tmp*'
        ClearUserTemp -Older_Than_Hours 24 -Path $Temp | Out-Null
        # Turned old while the clear ran, so the clear didn't count it.
        (Get-Item $new).CreationTimeUtc = (Get-Item $new).LastWriteTimeUtc = $script:ClearCutoffUtc.AddTicks(1)
        TestTempCleared -Older_Than_Hours 24 -Path $Temp | Should -BeTrue
    }

    It 'refuses folders that are not a user temp folder' {
        { ClearUserTemp -Path $root } | Should -Throw '*not a user temp folder*'
        { ClearUserTemp -Path 'C:\' } | Should -Throw
    }
}

Describe 'storage.disk-cleanup.run' {
    It 'fails when Disk Cleanup fails' {
        Mock Test-Path { $true }
        Mock New-ItemProperty { }
        Mock Remove-ItemProperty { }
        # A function named like the program runs instead of it.
        function cleanmgr.exe { $global:LASTEXITCODE = 5 }
        if ((Get-Command cleanmgr.exe).CommandType -ne 'Function') { throw 'The cleanmgr.exe stub is not in place.' }
        { RunDiskCleanup -Category 'Update Cleanup' } | Should -Throw '*exited with code 5*'
        Should -Invoke Remove-ItemProperty -Times 1
    }
}

Describe 'storage.files.recycle' {
    BeforeEach {
        $root = Join-Path ([IO.Path]::GetTempPath()) ("jumpbag-recycle-test-" + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $root -Force | Out-Null
    }

    AfterEach { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

    It 'writes the index Windows reads, and reads it back' {
        $index = Join-Path $root '$IABC123.txt'
        Write-RecycleIndex -Index $index -Original 'C:\Users\someone\Documents\report.txt' -Bytes 1234
        $read = Read-RecycleIndex -Index $index
        $read.original | Should -Be 'C:\Users\someone\Documents\report.txt'
        $read.data | Should -Be (Join-Path $root '$RABC123.txt')
        [BitConverter]::ToInt64([IO.File]::ReadAllBytes($index), 8) | Should -Be 1234
    }

    It 'refuses a whole drive and a path that is not there' {
        { Get-DeleteTarget -Path 'C:\' } | Should -Throw '*whole drive*'
        { Get-DeleteTarget -Path (Join-Path $root 'missing') } | Should -Throw "*doesn't exist*"
    }

    It 'measures a folder without following links in it' {
        New-Item -ItemType Directory -Path (Join-Path $root 'a') | Out-Null
        [IO.File]::WriteAllBytes((Join-Path $root 'a\one.bin'), (New-Object byte[] 1000))
        [IO.File]::WriteAllBytes((Join-Path $root 'two.bin'), (New-Object byte[] 24))
        New-Item -ItemType Junction -Path (Join-Path $root 'loop') -Target (Join-Path $root 'a') | Out-Null
        $measured = Measure-Item -Path $root
        $measured.bytes | Should -Be 1024
        $measured.files | Should -Be 2
        (Measure-Item -Path (Join-Path $root 'loop')).bytes | Should -Be 0
    }

    It 'skips an index whose path runs past its end' {
        $index = Join-Path $root '$IBROKEN.txt'
        Write-RecycleIndex -Index $index -Original 'C:\x.txt' -Bytes 1
        $bytes = [IO.File]::ReadAllBytes($index)
        [IO.File]::WriteAllBytes($index, $bytes[0..29])
        Read-RecycleIndex -Index $index | Should -BeNullOrEmpty
    }
}

Describe 'storage.files.delete' {
    It 'deletes a folder and reports what it freed' {
        $root = Join-Path ([IO.Path]::GetTempPath()) ("jumpbag-delete-test-" + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path (Join-Path $root 'sub') -Force | Out-Null
        [IO.File]::WriteAllBytes((Join-Path $root 'sub\x.bin'), (New-Object byte[] 4096))
        $result = DeleteItem -Path $root
        $result.bytesFreed | Should -Be 4096
        TestDeleted -Path $root | Should -BeTrue
    }
}

Describe 'storage.app-cache.clear' {
    BeforeAll {
        $PackFolder = (Resolve-Path "$PSScriptRoot/..").Path
        $saved = @{ USERPROFILE = $env:USERPROFILE; LOCALAPPDATA = $env:LOCALAPPDATA; APPDATA = $env:APPDATA }
    }

    BeforeEach {
        $script:ClearCutoffUtc = $null; $script:HeldFiles = @{}
        $fake = Join-Path ([IO.Path]::GetTempPath()) ("jumpbag-appcache-test-" + [guid]::NewGuid().ToString('N'))
        $env:USERPROFILE = $fake
        $env:LOCALAPPDATA = Join-Path $fake 'AppData\Local'
        $env:APPDATA = Join-Path $fake 'AppData\Roaming'
    }

    AfterEach {
        foreach ($name in $saved.Keys) { Set-Item -Path "env:$name" -Value $saved[$name] }
        Remove-Item -LiteralPath $fake -Recurse -Force -ErrorAction SilentlyContinue
    }

    It 'clears every catalog cache planted in a made-up profile, and keeps the folders' {
        foreach ($entry in Get-AppCacheCatalog) {
            $planted = foreach ($pattern in $entry.paths) {
                $folder = $pattern.Replace('%LOCALAPPDATA%', $env:LOCALAPPDATA).Replace('%APPDATA%', $env:APPDATA).Replace('%USERPROFILE%', $env:USERPROFILE).Replace('*', 'Default')
                New-Item -ItemType Directory -Path (Join-Path $folder 'deep') -Force | Out-Null
                Set-Content -LiteralPath (Join-Path $folder 'deep\entry.bin') -Value 'cached'
                $folder
            }

            $result = ClearAppCache -App $entry.id
            $result.folders.Count | Should -Be $planted.Count -Because $entry.id
            foreach ($folder in $planted) {
                Test-Path -LiteralPath $folder | Should -BeTrue -Because "$($entry.id) keeps $folder"
                Get-ChildItem -LiteralPath $folder -Recurse -Force | Should -BeNullOrEmpty -Because "$($entry.id) clears $folder"
            }
        }
    }

    It 'verify fails when a file nothing holds is left, and passes when a program holds it' {
        $cache = Join-Path $env:LOCALAPPDATA 'Google\Chrome\User Data\Default\Cache'
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $file = Join-Path $cache 'data_0'
        Set-Content -LiteralPath $file -Value 'x'
        { TestAppCacheCleared -App 'chrome' } | Should -Throw '*no program holds them*'
        # Read-only files (as in Go's module cache) count too, and stay read-only.
        (Get-Item -LiteralPath $file).IsReadOnly = $true
        { TestAppCacheCleared -App 'chrome' } | Should -Throw '*no program holds them*'
        (Get-Item -LiteralPath $file).IsReadOnly | Should -BeTrue

        $held = [IO.File]::Open($file, 'Open', 'Read', 'None')
        try { TestAppCacheCleared -App 'chrome' | Should -BeTrue } finally { $held.Dispose() }
    }

    It 'verify passes when a program runs from a file that is left' {
        $cache = Join-Path $env:USERPROFILE 'go\pkg\mod'
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $exe = Join-Path $cache 'tool.exe'
        Copy-Item -LiteralPath "$env:SystemRoot\System32\PING.EXE" -Destination $exe
        (Get-Item -LiteralPath $exe).IsReadOnly = $true
        $running = Start-Process -FilePath $exe -ArgumentList '-n', '30', '127.0.0.1' -WindowStyle Hidden -PassThru
        try {
            (ClearDevCache -Cache 'go').filesInUseSkipped | Should -Be 1
            TestDevCacheCleared -Cache 'go' | Should -BeTrue
        }
        finally { $running.Kill(); $running.WaitForExit() }
        # The clear skipped it for a good reason, so letting go of it later doesn't fail the check.
        TestDevCacheCleared -Cache 'go' | Should -BeTrue
    }

    It 'verify passes when a file is written after the clear, and fails when an old one is left' {
        $cache = Join-Path $env:LOCALAPPDATA 'npm-cache'
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $cache 'before') -Value 'x'
        ClearDevCache -Cache 'npm' | Out-Null
        Set-Content -LiteralPath (Join-Path $cache 'after') -Value 'x'
        # As an extracted archive: an old write date, a new creation date.
        $unpacked = Join-Path $cache 'unpacked'
        Set-Content -LiteralPath $unpacked -Value 'x'
        (Get-Item -LiteralPath $unpacked).LastWriteTime = (Get-Date).AddYears(-1)
        TestDevCacheCleared -Cache 'npm' | Should -BeTrue

        $left = Join-Path $cache 'left'
        Set-Content -LiteralPath $left -Value 'x'
        (Get-Item -LiteralPath $left).CreationTime = (Get-Item -LiteralPath $left).LastWriteTime = (Get-Date).AddDays(-1)
        { TestDevCacheCleared -Cache 'npm' } | Should -Throw '*1 file(s)*no program holds them*left*'
    }

    It 'verify passes when a file held during the clear is let go before the check' {
        $cache = Join-Path $env:LOCALAPPDATA 'Google\Chrome\User Data\Default\Cache'
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $file = Join-Path $cache 'data_0'
        Set-Content -LiteralPath $file -Value 'x'
        $held = [IO.File]::Open($file, 'Open', 'Read', 'None')
        try { (ClearAppCache -App 'chrome').filesInUseSkipped | Should -Be 1 } finally { $held.Dispose() }
        TestAppCacheCleared -App 'chrome' | Should -BeTrue
    }

    It 'verify says so when Windows denies access to a file that is left' {
        $cache = Join-Path $env:LOCALAPPDATA 'npm-cache'
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $file = Join-Path $cache 'denied'
        Set-Content -LiteralPath $file -Value 'x'
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        icacls.exe $file /deny "*${me}:(WD)" | Out-Null
        try {
            $caught = $null
            try { TestDevCacheCleared -Cache 'npm' } catch { $caught = $_.Exception.Message }
            $caught | Should -BeLike '*Windows denies access*denied*'
            $caught | Should -Not -BeLike '*no program holds*'
        }
        finally { icacls.exe $file /remove:d "*$me" | Out-Null }
    }

    It 'verify says so when Windows denies access to a folder' {
        $cache = Join-Path $env:LOCALAPPDATA 'npm-cache'
        $folder = Join-Path $cache 'closed'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'left') -Value 'x'
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        icacls.exe $folder /deny "*${me}:(RD)" | Out-Null
        try { { TestDevCacheCleared -Cache 'npm' } | Should -Throw "*1 folder(s) weren't checked*closed*" }
        finally { icacls.exe $folder /remove:d "*$me" | Out-Null }
    }

    It 'verify of the Maven clear looks at the Maven repository' {
        $repository = Join-Path $env:USERPROFILE '.m2\repository'
        New-Item -ItemType Directory -Path $repository -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $repository 'a.jar') -Value 'x'
        { TestMavenCacheCleared } | Should -Throw '*a.jar*'
        ClearMavenCache | Out-Null
        TestMavenCacheCleared | Should -BeTrue
    }

    It 'leaves the rest of the app folder alone' {
        $chrome = Join-Path $env:LOCALAPPDATA 'Google\Chrome\User Data\Default'
        New-Item -ItemType Directory -Path (Join-Path $chrome 'Cache') -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $chrome 'Cache\data_0') -Value 'x'
        Set-Content -LiteralPath (Join-Path $chrome 'Bookmarks') -Value 'keep me'
        ClearAppCache -App 'chrome' | Out-Null
        Test-Path -LiteralPath (Join-Path $chrome 'Bookmarks') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $chrome 'Cache\data_0') | Should -BeFalse
    }

    It 'keeps Spotify offline songs in Storage and clears only Data' {
        $spotify = Join-Path $env:LOCALAPPDATA 'Spotify'
        New-Item -ItemType Directory -Path (Join-Path $spotify 'Storage') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $spotify 'Data') -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $spotify 'Storage\offline.bnk') -Value 'song'
        Set-Content -LiteralPath (Join-Path $spotify 'Data\stream.file') -Value 'cache'
        ClearAppCache -App 'spotify' | Out-Null
        Test-Path -LiteralPath (Join-Path $spotify 'Storage\offline.bnk') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $spotify 'Data\stream.file') | Should -BeFalse
    }

    It 'keeps Steam and Epic cookie files while clearing their caches' {
        $steam = Join-Path $env:LOCALAPPDATA 'Steam\htmlcache'
        New-Item -ItemType Directory -Path (Join-Path $steam 'Cache') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $steam 'Network') -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $steam 'Cookies') -Value 'session'
        Set-Content -LiteralPath (Join-Path $steam 'Network\Cookies') -Value 'session'
        Set-Content -LiteralPath (Join-Path $steam 'Cache\data_0') -Value 'cache'
        ClearAppCache -App 'steam' | Out-Null
        Test-Path -LiteralPath (Join-Path $steam 'Cookies') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $steam 'Network\Cookies') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $steam 'Cache\data_0') | Should -BeFalse

        $epic = Join-Path $env:LOCALAPPDATA 'EpicGamesLauncher\Saved\webcache_4430'
        New-Item -ItemType Directory -Path (Join-Path $epic 'Cache') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $epic 'Code Cache') -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $epic 'Cookies') -Value 'session'
        Set-Content -LiteralPath (Join-Path $epic 'Cookies-journal') -Value 'session'
        Set-Content -LiteralPath (Join-Path $epic 'Cache\data_0') -Value 'cache'
        Set-Content -LiteralPath (Join-Path $epic 'Code Cache\js') -Value 'cache'
        ClearAppCache -App 'epic' | Out-Null
        Test-Path -LiteralPath (Join-Path $epic 'Cookies') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $epic 'Cookies-journal') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $epic 'Cache\data_0') | Should -BeFalse
        Test-Path -LiteralPath (Join-Path $epic 'Code Cache\js') | Should -BeFalse
    }

    It 'refuses an app it does not know, and one that is running' {
        { Resolve-AppCache -App 'not-an-app' } | Should -Throw '*Unknown app cache*'

        $pack = Join-Path $fake 'pack'
        New-Item -ItemType Directory -Path (Join-Path $pack 'actions') -Force | Out-Null
        $running = (Get-Process -Id $PID).ProcessName
        @{ caches = @(@{ id = 'me'; name = 'This shell'; processes = @($running); paths = @('%LOCALAPPDATA%\Me\Cache') }) } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $pack 'actions\app-caches.json')
        $PackFolder = $pack
        { AppCacheNotRunning -App 'me' } | Should -Throw "*Close $running*"
    }
}
