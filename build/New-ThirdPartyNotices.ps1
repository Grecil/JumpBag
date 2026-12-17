<#
.SYNOPSIS
    Writes THIRD-PARTY-NOTICES.txt for a release: every library inside the programs, with its licence and notices.

.DESCRIPTION
    Reads what the last publish for -Runtime resolved (obj\project.assets.json of the four programs), so the list
    can't fall behind the packages. It lists each package that puts a file in the release and the .NET runtime,
    then the licence texts, then every licence and notice file the packages carry, each once.

    Stops when a package names a licence this script has no text for, and carries no licence file: read that licence
    and decide before releasing. Publish-Release.ps1 runs this after each publish.
#>
param(
    [Parameter(Mandatory)] [string] $Runtime,
    [Parameter(Mandatory)] [string] $Out
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$rule = '=' * 100

# The licences named by identifier only. Apache-2.0 is JumpBag's own, whose text is in LICENSE.
$texts = [ordered]@{
    'MIT' = @'
Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
'@
    'BSD-2-Clause' = @'
Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF
THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
'@
    'Apache-2.0' = 'The full text is in the LICENSE file beside this one.'
}

function Read-Notice([string] $File) {
    if ([IO.Path]::GetExtension($File) -eq '.rtf') {
        Add-Type -AssemblyName System.Windows.Forms
        $box = New-Object System.Windows.Forms.RichTextBox
        try { $box.Rtf = [IO.File]::ReadAllText($File); $text = $box.Text } finally { $box.Dispose() }
    }
    else { $text = [IO.File]::ReadAllText($File) }
    ($text -replace "`r`n?", "`n").Trim()
}

# Each package's folder, for the packages whose files ship and the .NET runtime packs.
$folders = @{}
foreach ($project in 'JumpBag.Cli', 'JumpBag.Mcp', 'JumpBag.Service', 'JumpBag.Tray') {
    $assets = Get-Content (Join-Path $repo "src\$project\obj\project.assets.json") -Raw | ConvertFrom-Json
    $roots = $assets.packageFolders.PSObject.Properties.Name
    $target = $assets.targets.PSObject.Properties | Where-Object { $_.Name -like "*/$Runtime" }
    if (-not $target) { throw "$project wasn't published for $Runtime last: run Publish-Release.ps1." }

    $ids = @(foreach ($package in $target.Value.PSObject.Properties) {
        if ($package.Value.type -ne 'package') { continue }
        $files = foreach ($kind in 'runtime', 'native', 'runtimeTargets') { if ($package.Value.$kind) { $package.Value.$kind.PSObject.Properties.Name } }
        if ($files | Where-Object { $_ -notlike '*/_._' }) { $package.Name }
    })
    $ids += foreach ($framework in $assets.project.frameworks.PSObject.Properties.Value) {
        $framework.downloadDependencies | Where-Object { $_.name -like "Microsoft.*.App.Runtime.$Runtime" } |
            ForEach-Object { "$($_.name)/$(($_.version -split ',')[0].Trim('[', ' '))" }
    }
    foreach ($id in $ids) {
        $relative = $id.ToLowerInvariant() -replace '/', '\'
        $folder = $roots | ForEach-Object { Join-Path $_ $relative } | Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $folder) { throw "$id isn't in the package folders ($($roots -join ', '))." }
        $folders[$id] = $folder
    }
}
if (-not ($folders.Keys -like 'Microsoft.NETCore.App.Runtime.*')) { throw 'The .NET runtime is missing from the list: is this a self-contained publish?' }

$list = New-Object Collections.Generic.List[string]
$used = @{}
$notices = [ordered]@{}   # the text, and the packages that carry it
foreach ($id in $folders.Keys | Sort-Object) {
    $spec = New-Object Xml.XmlDocument
    $spec.Load((Get-ChildItem $folders[$id] -Filter '*.nuspec' | Select-Object -First 1).FullName)
    $meta = $spec.package.metadata
    $files = @(Get-ChildItem $folders[$id] -File | Where-Object { $_.Name -match '^(licen[cs]e|third-?party-?notices?|notice|copying|dotnet_library_license)\b' })
    $licence = if ($meta.license.type -eq 'expression') { $meta.license.'#text' } else { $null }
    if ($licence -and $texts.Contains($licence)) { $used[$licence] = $true }
    elseif (-not ($files.Name -match 'licen[cs]e')) { throw "$id has licence '$licence' ($($meta.licenseUrl)), which this script has no text for, and no licence file." }
    else { $licence = 'its own terms, below' }

    $copyright = if ($meta.copyright) { $meta.copyright } else { $meta.authors }
    if ($copyright -notmatch 'copyright|\u00A9') { $copyright = "Copyright (c) $copyright" }
    $list.Add("$($id -replace '/', ' ')`n    $licence. $copyright`n    $($meta.projectUrl)")
    foreach ($file in $files) {
        $text = Read-Notice $file.FullName
        if (-not $notices.Contains($text)) { $notices[$text] = New-Object Collections.Generic.List[string] }
        $notices[$text].Add("$($id -replace '/', ' ')")
    }
}

$parts = @("JumpBag is licensed under the Apache License 2.0 (LICENSE). Its programs contain the libraries below, each under its own`nlicence: first the list, then the licence texts, then the licence and notice files the libraries carry.")
$parts += $list
foreach ($name in $texts.Keys) { if ($used[$name]) { $parts += "$rule`n$name`n$rule`n`n$($texts[$name] -replace "`r`n?", "`n")" } }
foreach ($text in $notices.Keys) {
    $from = $notices[$text]
    $heading = if ($from.Count -gt 4) { "$($from[0]), $($from[1]) and $($from.Count - 2) more" } else { $from -join ', ' }
    $parts += "$rule`nFrom $heading`n$rule`n`n$text"
}
[IO.File]::WriteAllText($Out, (($parts -join "`n`n") + "`n").Replace("`n", "`r`n"), (New-Object Text.UTF8Encoding $false))
Write-Host "   $(Split-Path $Out -Leaf): $($folders.Count) libraries, $($notices.Count) licence and notice files"
