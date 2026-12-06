$ErrorActionPreference = 'Stop'
foreach ($browserName in @('Google\Chrome', 'Microsoft\Edge')) {
    $registryPath = "HKCU:\Software\$browserName\NativeMessagingHosts\com.lingocaption.browser"
    if (Test-Path -LiteralPath $registryPath) { Remove-Item -LiteralPath $registryPath }
}
Write-Host '已移除当前用户的 Chrome / Edge 桥接注册；安装文件保留。'
