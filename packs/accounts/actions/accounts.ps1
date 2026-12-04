# Accounts: administrator membership. Groups and accounts are found by SID and WMI, so this works in any
# display language; changes go through net.exe, which Windows has always used for local groups.

function Get-AdminGroupName {
    $group = @(Get-CimInstance -ClassName Win32_Group -Filter "LocalAccount = TRUE AND SID = 'S-1-5-32-544'")
    if ($group.Count -eq 0) { throw 'The Administrators group was not found.' }
    return "$($group[0].Name)"
}

function Get-AdminNames {
    $group = Get-AdminGroupName
    $members = @(Get-CimInstance -Query "ASSOCIATORS OF {Win32_Group.Domain='$env:COMPUTERNAME',Name='$group'} WHERE AssocClass = Win32_GroupUser ResultRole = PartComponent")
    return , @($members | Where-Object { "$($_.Domain)" -eq $env:COMPUTERNAME } | ForEach-Object { "$($_.Name)" })
}

function Get-EnabledAdminNames {
    # Get-AdminNames returns its list as one object (so an empty list stays a list); assigning it first
    # unwraps it. Piping it straight into Where-Object would hand over the whole list as a single item.
    $admins = Get-AdminNames
    return , @($admins | Where-Object {
            $member = $_
            @(Get-CimInstance -ClassName Win32_UserAccount -Filter "LocalAccount = TRUE AND Name = '$($member.Replace("'", "\'"))' AND Disabled = FALSE").Count -gt 0
        })
}

function Get-Account {
    param([string] $Name)
    if ($Name -notmatch '^[^"/\\\[\]:;|=,+*?<>@]{1,20}$') { throw "'$Name' isn't a local account name." }
    $account = @(Get-CimInstance -ClassName Win32_UserAccount -Filter "LocalAccount = TRUE AND Name = '$($Name.Replace("'", "\'"))'")
    if ($account.Count -eq 0) { throw "There's no local account named '$Name'. get_accounts lists them." }
    return $account[0]
}

function CanGrant {
    param([string] $Name)
    $account = Get-Account -Name $Name
    if ($account.Disabled) { throw "$Name is disabled; enable it in Computer Management first if it should be used." }
    if ("$($account.SID)" -match '-50[0-3]$') { throw "$Name is a built-in account; it isn't changed." }
    return $true
}

function CanRevoke {
    param([string] $Name)
    $account = Get-Account -Name $Name
    if ($Name -eq $env:USERNAME) { throw "That's the account you're signed in with; removing its admin rights would lock you out of admin tasks. Do it from another admin account." }
    $enabledAdmins = Get-EnabledAdminNames
    if ($enabledAdmins -notcontains $Name) { throw "$Name isn't an administrator." }
    if ($enabledAdmins.Count -le 1) { throw "$Name is the only enabled administrator; the PC needs at least one." }
    return $true
}

function GetAdmin {
    param([string] $Name)
    return @{ name = $Name; administrator = ((Get-AdminNames) -contains $Name) }
}

function Set-Admin {
    param([string] $Name, [bool] $Administrator)
    $group = Get-AdminGroupName
    $verb = if ($Administrator) { '/add' } else { '/delete' }
    $output = (& net.exe localgroup $group $Name $verb 2>&1 | Out-String).Trim()
    # 1378: already a member; 1377: not a member. Either way the state is what was asked for.
    if ($LASTEXITCODE -ne 0 -and $output -notmatch '1378|1377') { throw "net localgroup failed: $output" }
}

function Grant {
    param([string] $Name)
    Set-Admin -Name $Name -Administrator $true
}

function Revoke {
    param([string] $Name)
    Set-Admin -Name $Name -Administrator $false
}

function TestAdmin {
    param([string] $Name)
    return (GetAdmin -Name $Name).administrator
}

function TestNotAdmin {
    param([string] $Name)
    return -not (GetAdmin -Name $Name).administrator
}

function RestoreAdmin {
    param([hashtable] $Captured)
    Set-Admin -Name $Captured.name -Administrator ([bool] $Captured.administrator)
}
