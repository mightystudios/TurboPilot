[CmdletBinding(SupportsShouldProcess = $true)]
param()

$ErrorActionPreference = 'Stop'
$accountName = 'TurboPilot'
$fastSwitchingPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$fastSwitchingValue = 'HideFastUserSwitching'

function Test-IsAdministrator {
	$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
	$principal = [Security.Principal.WindowsPrincipal]::new($identity)
	return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-SecureStringEqual {
	param(
		[Parameter(Mandatory)] [Security.SecureString] $First,
		[Parameter(Mandatory)] [Security.SecureString] $Second
	)

	$firstPointer = [IntPtr]::Zero
	$secondPointer = [IntPtr]::Zero
	try {
		$firstPointer = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($First)
		$secondPointer = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($Second)
		for ($index = 0; $index -lt $First.Length; $index++) {
			if ([Runtime.InteropServices.Marshal]::ReadInt16($firstPointer, $index * 2) -ne
				[Runtime.InteropServices.Marshal]::ReadInt16($secondPointer, $index * 2)) {
				return $false
			}
		}
		return $First.Length -eq $Second.Length
	}
	finally {
		if ($firstPointer -ne [IntPtr]::Zero) {
			[Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($firstPointer)
		}
		if ($secondPointer -ne [IntPtr]::Zero) {
			[Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($secondPointer)
		}
	}
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
	throw 'This script requires Windows.'
}

if ($WhatIfPreference) {
	Write-Output "What if: Would create the local standard account '$accountName' and require a password change at first sign-in."
	Write-Output "What if: Would set $fastSwitchingValue=0 under $fastSwitchingPath."
	return
}

foreach ($commandName in @('Get-LocalUser', 'New-LocalUser', 'Set-LocalUser', 'Get-LocalGroup', 'Get-LocalGroupMember', 'Add-LocalGroupMember')) {
	if (-not (Get-Command $commandName -ErrorAction SilentlyContinue)) {
		throw "Required command '$commandName' is unavailable. Use 64-bit Windows PowerShell or PowerShell 7 on Windows. No changes were made."
	}
}

if (-not (Test-IsAdministrator)) {
	throw 'Run this script from an elevated PowerShell window (Run as administrator). No changes were made.'
}

if (Get-LocalUser -Name $accountName -ErrorAction SilentlyContinue) {
	throw "The local account '$accountName' already exists. No account or policy changes were made. Inspect it manually before continuing."
}

$administratorsGroup = Get-LocalGroup -SID 'S-1-5-32-544'
$usersGroup = Get-LocalGroup -SID 'S-1-5-32-545'
$existingSetting = Get-ItemProperty -Path $fastSwitchingPath -Name $fastSwitchingValue -ErrorAction SilentlyContinue

if (-not $PSCmdlet.ShouldProcess("Local standard account '$accountName'", 'Create account and require password change at first sign-in')) {
	Write-Output "Would create the local standard account '$accountName' and require a password change at first sign-in."
	Write-Output "Would set $fastSwitchingValue=0 under $fastSwitchingPath."
	return
}

$initialPassword = Read-Host 'Enter a temporary password for the TurboPilot account. Windows will require it to be changed at first sign-in.' -AsSecureString
if ($initialPassword.Length -eq 0) {
	throw 'The temporary password cannot be empty. No changes were made.'
}
$confirmation = Read-Host 'Confirm the temporary password' -AsSecureString
if (-not (Test-SecureStringEqual -First $initialPassword -Second $confirmation)) {
	throw 'The passwords did not match. No changes were made.'
}

$user = New-LocalUser `
	-Name $accountName `
	-Password $initialPassword `
	-Description 'Local account for TurboPilot.' `
	-AccountNeverExpires `
	-PasswordNeverExpires:$false

try {
	$usersMembers = @(Get-LocalGroupMember -Group $usersGroup)
	if (-not ($usersMembers | Where-Object { $_.SID.Value -eq $user.SID.Value })) {
		Add-LocalGroupMember -Group $usersGroup -Member $user
	}
	Set-LocalUser -Name $accountName -UserMayChangePassword $true -PasswordNeverExpires $false

	$adsiUser = [ADSI]("WinNT://./{0},user" -f $accountName)
	$adsiUser.PasswordExpired = 1
	$adsiUser.SetInfo()

	New-Item -Path $fastSwitchingPath -Force | Out-Null
	New-ItemProperty `
		-Path $fastSwitchingPath `
		-Name $fastSwitchingValue `
		-PropertyType DWord `
		-Value 0 `
		-Force | Out-Null
}
catch {
	throw "Account creation started but setup did not finish: $($_.Exception.Message) The '$accountName' account may exist; inspect it before rerunning."
}
finally {
	$initialPassword.Dispose()
	$confirmation.Dispose()
}

$adminMembers = @(Get-LocalGroupMember -Group $administratorsGroup)
$createdSid = $user.SID.Value
if ($adminMembers | Where-Object { $_.SID.Value -eq $createdSid }) {
	throw "The '$accountName' account unexpectedly belongs to Administrators. Remove it from that group before use."
}

Write-Output "Created '$accountName' as a local standard user and required a password change at first sign-in."
Write-Output "Enabled the Fast User Switching entry point by setting $fastSwitchingValue=0. Sign out and back in if the switch option is not immediately visible."
Write-Output 'At the sign-in screen, select TurboPilot, enter the temporary password you supplied, and choose a new password when Windows prompts.'
Write-Warning 'Keep the TurboPilot profile and workspace free of credentials or personal files. This account separation is not a VM or process sandbox.'
