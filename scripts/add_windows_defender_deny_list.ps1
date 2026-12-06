[CmdletBinding(SupportsShouldProcess = $true)]
param()

$ErrorActionPreference = 'Stop'

$hostnames = @(
	'sanmaohe.oss-cn-beijing.aliyuncs.com'
	'routify-file-proxy-sg.oss-ap-southeast-1.aliyuncs.com'
	'routify-file-proxy-sg.oss-ap-southeast-1-internal.aliyuncs.com'
	'routify-file-proxy-sg.oss-accelerate.aliyuncs.com'
	'sanmaoheihei-oss.oss-cn-beijing.aliyuncs.com'
	'r8-detect-deps.oss-us-east-1.aliyuncs.com'
	'r001-cs.oss-cn-hangzhou.aliyuncs.com'
	'rumo.oss-cn-qingdao.aliyuncs.com'
	'rally9-high-9200.oss-cn-shanghai.aliyuncs.com'
	'r0ck3t-upload.oss-cn-hangzhou.aliyuncs.com'
	'detection-objects-x9k2m3v7p1q4.oss-cn-hangzhou.aliyuncs.com'
	'eval-llm-1.oss-ap-southeast-1.aliyuncs.com'
	'rce-testing-bucket-711.s3.us-west-2.amazonaws.com'
	'lattice-gtm-files.s3-website-us-east-1.amazonaws.com'
	'r0bodycti01.blob.core.windows.net'
	'tempfiles.xty.cc'
	'probe.tmpfiles.org'
	'r0ck3t.net'
	'r0body.com'
	'r0cb35.com'
)

function Test-IsAdministrator {
	$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
	$principal = [Security.Principal.WindowsPrincipal]::new($identity)
	return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
	throw 'This script requires Windows PowerShell or PowerShell 7 on Windows.'
}

if (-not (Test-IsAdministrator)) {
	throw 'Run this script from an elevated PowerShell window (Run as administrator). No firewall changes were made.'
}

$requiredCommands = @(
	'Get-NetFirewallDynamicKeywordAddress'
	'New-NetFirewallDynamicKeywordAddress'
	'New-NetFirewallRule'
	'Get-NetFirewallRule'
)
$firewallCommands = @{}
foreach ($commandName in $requiredCommands) {
	$firewallCommand = Get-Command $commandName -ErrorAction SilentlyContinue
	if (-not $firewallCommand) {
		throw "Required Windows Firewall command '$commandName' is unavailable. This Windows installation does not expose FQDN dynamic keyword firewall support; no firewall changes were made."
	}
	$firewallCommands[$commandName] = $firewallCommand
}

if (-not $firewallCommands['New-NetFirewallRule'].Parameters.ContainsKey('RemoteDynamicKeywordAddresses')) {
	throw 'New-NetFirewallRule does not support FQDN dynamic keyword addresses on this Windows installation; no firewall changes were made.'
}

$existingAddresses = @(Get-NetFirewallDynamicKeywordAddress -All)
$addedRules = 0
$existingRules = 0

foreach ($hostname in $hostnames) {
	$ruleName = 'QwenPhoneHomeBlock-' + $hostname
	$rule = Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue
	if ($rule) {
		Write-Output "Already present: $hostname"
		$existingRules++
		continue
	}

	$address = $existingAddresses | Where-Object { $_.Keyword -eq $hostname } | Select-Object -First 1
	$addressId = if ($address) { [string]$address.Id } else { '{' + [guid]::NewGuid().ToString() + '}' }

	if (-not $PSCmdlet.ShouldProcess($hostname, 'Add outbound Windows Defender Firewall block rule')) {
		continue
	}

	try {
		if (-not $address) {
			$address = New-NetFirewallDynamicKeywordAddress `
				-Id $addressId `
				-Keyword $hostname `
				-AutoResolve $true
			$existingAddresses += $address
			$addressId = [string]$address.Id
		}

		New-NetFirewallRule `
			-Name $ruleName `
			-DisplayName "Block outbound traffic to $hostname" `
			-Description 'Host-specific outbound block from the Qwen Phone-Home Shield examples. This is not a comprehensive egress control.' `
			-Direction Outbound `
			-Action Block `
			-Enabled True `
			-Profile Any `
			-Protocol Any `
			-RemoteDynamicKeywordAddresses $addressId `
			-PolicyStore PersistentStore | Out-Null

		Write-Output "Added outbound block: $hostname"
		$addedRules++
	}
	catch {
		throw "Could not add the block rule for '$hostname'. $($_.Exception.Message) Previously added entries remain in place; inspect rules named 'QwenPhoneHomeBlock-*' before rerunning."
	}
}

if ($WhatIfPreference) {
	Write-Output 'Preview only: no firewall rules were added.'
}
else {
	Write-Output "Complete. Added $addedRules rule(s); $existingRules rule(s) already existed."
	Write-Warning 'This blocks only the listed hostnames and is not a general outbound network sandbox. Hostname/IP changes, alternate names, direct-IP connections, or other protocols may bypass this list.'
	Write-Warning "To remove these rules manually, use Get-NetFirewallRule -Name 'QwenPhoneHomeBlock-*' | Remove-NetFirewallRule, then remove only corresponding dynamic keyword addresses after confirming they are not used by other rules."
}
