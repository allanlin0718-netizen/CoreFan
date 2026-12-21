<#
.SYNOPSIS
  在运行华硕官方 Armoury Crate Uninstall Tool 并重启后，彻底清理残余的奥创/AURA/降噪/AXSP/AsIO 组件、后台服务、计划任务、注册表与目录。
  不会触碰 Realtek 声卡/网卡驱动、XMOS 漫步者驱动或 AMD 芯片组驱动。

.PARAMETER RemoveDts
  加上 -RemoveDts 参数时，连同 DTSCustomforAsus 音效应用一并卸载。

.PARAMETER KeepAiNoise
  加上 -KeepAiNoise 参数时，保留华硕双向 AI 降噪（默认一并清理）。
#>
param(
    [switch]$RemoveDts,
    [switch]$KeepAiNoise
)

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "请右键使用【管理员身份】运行 Windows PowerShell 再执行本脚本！" -ForegroundColor Red
    exit 1
}

Write-Host "=== 1. 卸载残留 UWP 应用 ===" -ForegroundColor Cyan
$appxTargets = @('B9ECED6F.ArmouryCrate')
if ($RemoveDts) { $appxTargets += 'DTSInc.DTSCustomforAsus' }
foreach ($name in $appxTargets) {
    Get-AppxPackage -AllUsers | Where-Object { $_.Name -like "*$name*" } | ForEach-Object {
        Write-Host "  移除 AppX: $($_.PackageFullName)"
        Remove-AppxPackage -Package $_.PackageFullName -AllUsers -ErrorAction SilentlyContinue
        Remove-AppxPackage -Package $_.PackageFullName -ErrorAction SilentlyContinue
    }
    Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -like "*$name*" } | ForEach-Object {
        Write-Host "  移除预装包: $($_.PackageName)"
        Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction SilentlyContinue | Out-Null
    }
}

Write-Host "`n=== 2. 卸载残留 MSI 子组件与孤儿卸载项 ===" -ForegroundColor Cyan
$msiNamePatterns = @(
    'ARMOURY CRATE',
    'ROG Live Service',
    'ASUS Framework Service',
    'ASUS Update Helper',
    'ASUS Motherboard',
    'ASUS AIOFan HAL',
    'ASUS AURA',
    'AURA Service',
    'AURA DRAM Component',
    'AURA lighting effect',
    'ASUS Aura SDK',
    'AniMe Matrix',
    'ROGFontInstaller',
    'GameSDK Service',
    'Patriot Viper DRAM RGB',
    'Patriot Viper M2 SSD RGB',
    'Kingston AURA DRAM Component',
    'WD_BLACK AN1500'
)
if (-not $KeepAiNoise) {
    $msiNamePatterns += 'Two-Way AI Noise Cancelation'
}

$uninstallRoots = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
)
foreach ($root in $uninstallRoots) {
    Get-ItemProperty -Path $root -ErrorAction SilentlyContinue | ForEach-Object {
        $dn = "$($_.DisplayName)"
        $us = "$($_.UninstallString)"
        $loc = "$($_.InstallLocation)"
        $keyPath = $_.PSPath

        # 清理指向已不存在 ArmouryDevice 目录的空白名称 InstallShield 残留项
        if ([string]::IsNullOrWhiteSpace($dn) -and $loc -like '*ArmouryDevice*') {
            Write-Host "  移除孤儿 InstallShield 注册表项: $($_.PSChildName) ($loc)"
            Remove-Item -LiteralPath $keyPath -Recurse -Force -ErrorAction SilentlyContinue
            return
        }

        if ([string]::IsNullOrWhiteSpace($dn)) { return }
        $matched = $false
        foreach ($pat in $msiNamePatterns) {
            if ($dn -like "*$pat*") { $matched = $true; break }
        }
        if ($matched) {
            if ($us -match '\{[0-9A-Fa-f\-]{36}\}') {
                $guid = $Matches[0]
                Write-Host "  MSI 卸载: $dn ($guid)"
                Start-Process 'msiexec.exe' -ArgumentList "/x $guid /qn /norestart" -Wait -NoNewWindow
            } elseif ($dn -eq 'Two-Way AI Noise Cancelation') {
                $uninstExe = 'C:\Program Files\Two-Way AI Noise Cancelation\uninst.exe'
                if (Test-Path -LiteralPath $uninstExe) {
                    Write-Host "  运行卸载程序: $uninstExe"
                    Start-Process -FilePath $uninstExe -ArgumentList '/S' -Wait -NoNewWindow
                } else {
                    Write-Host "  清理孤儿卸载项: $dn"
                    Remove-Item -LiteralPath $keyPath -Recurse -Force -ErrorAction SilentlyContinue
                }
            } else {
                Write-Host "  跳过非 MSI 条目: $dn" -ForegroundColor Yellow
            }
        }
    }
}

Write-Host "`n=== 3. 停止并移除残留后台服务与老旧 AsIO 驱动服务 ===" -ForegroundColor Cyan
$services = @(
    'ArmouryCrateService',
    'ArmouryCrateControlInterface',
    'AsusFanControlService',
    'AsusCertService',
    'LightingService',
    'ROG Live Service',
    'AsusROGLSLService',
    'AsusUpdateCheck',
    'asus',
    'asusm',
    'ASUSFrameworkService',
    'GameSDK Service',
    'asComSvc',
    'AsUpIO',
    'Asusgio2',
    'Asusgio3'
)
foreach ($svc in $services) {
    $regSvc = "HKLM:\SYSTEM\CurrentControlSet\Services\$svc"
    if ((Get-Service -Name $svc -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $regSvc)) {
        Write-Host "  停止并删除服务: $svc"
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        & sc.exe stop "$svc" 2>&1 | Out-Null
        & sc.exe delete "$svc" 2>&1 | Out-Null
    }
}

Write-Host "`n=== 4. 清理 ASUS 计划任务 ===" -ForegroundColor Cyan
$taskPatterns = @('AcPowerNotification', 'ArmourySocketServer', 'Framework Service', 'Armoury')
if (-not $KeepAiNoise) { $taskPatterns += 'NoiseCancelingEngine' }
Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object {
    $_.TaskPath -like '\ASUS\*'
} | ForEach-Object {
    $tn = $_.TaskName
    $shouldDel = $false
    foreach ($tp in $taskPatterns) {
        if ($tn -like "*$tp*") { $shouldDel = $true; break }
    }
    if ($shouldDel) {
        Write-Host "  删除计划任务: $($_.TaskPath)$tn"
        Stop-ScheduledTask -TaskName $tn -TaskPath $_.TaskPath -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $tn -TaskPath $_.TaskPath -Confirm:$false -ErrorAction SilentlyContinue
    }
}

Write-Host "`n=== 5. 清理残留文件夹 ===" -ForegroundColor Cyan
$dirsToClean = @(
    'C:\Program Files\ASUS',
    'C:\Program Files (x86)\ASUS\ArmouryDevice',
    'C:\Program Files (x86)\ASUS\ASUS Framework Service',
    'C:\Program Files (x86)\ASUS\AsusCertService',
    'C:\Program Files (x86)\ASUS\AsusFanControlService',
    'C:\Program Files (x86)\ASUS\AXSP',
    'C:\Program Files (x86)\ASUS\VGA COM',
    'C:\Program Files (x86)\LightingService',
    'C:\ProgramData\ASUS',
    "$env:LOCALAPPDATA\ASUS"
)
if (-not $KeepAiNoise) {
    $dirsToClean += 'C:\Program Files\Two-Way AI Noise Cancelation'
}
foreach ($d in $dirsToClean) {
    if (Test-Path -LiteralPath $d) {
        Write-Host "  删除目录: $d"
        Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue
    }
}
# 若 C:\Program Files (x86)\ASUS 已空，顺手删除
if ((Test-Path 'C:\Program Files (x86)\ASUS') -and -not (Get-ChildItem 'C:\Program Files (x86)\ASUS' -Force -ErrorAction SilentlyContinue)) {
    Remove-Item 'C:\Program Files (x86)\ASUS' -Force -ErrorAction SilentlyContinue
}

Write-Host "`n全部残余已清理完毕！建议重启一次电脑，彻底释放已卸载的内核驱动。" -ForegroundColor Green
