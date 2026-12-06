param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-p]{32}$')][string[]]$ExtensionId,
    [string]$InstallDirectory = (Join-Path $env:LOCALAPPDATA 'LingoCaption\BrowserBridge')
)
$ErrorActionPreference = 'Stop'
$repoDirectory = Split-Path $PSScriptRoot -Parent
$bridgeDirectory = [IO.Path]::GetFullPath($InstallDirectory)
dotnet publish (Join-Path $repoDirectory 'src\LingoCaption.NativeHost\LingoCaption.NativeHost.csproj') -c Release -r win-x64 --self-contained false -o $bridgeDirectory
if ($LASTEXITCODE -ne 0) { throw '桥接构建失败。' }
$manifestPath = Join-Path $bridgeDirectory 'com.lingocaption.browser.json'
$manifest = @{
    name = 'com.lingocaption.browser'
    description = 'LingoCaption browser subtitle bridge'
    path = (Join-Path $bridgeDirectory 'LingoCaption.NativeHost.exe')
    type = 'stdio'
    allowed_origins = @($ExtensionId | ForEach-Object { "chrome-extension://$_/" })
}
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
foreach ($browserName in @('Google\Chrome', 'Microsoft\Edge')) {
    $registryPath = "HKCU:\Software\$browserName\NativeMessagingHosts\com.lingocaption.browser"
    New-Item -Path $registryPath -Force | Out-Null
    Set-Item -LiteralPath $registryPath -Value $manifestPath
}
Write-Host '浏览器桥接已注册。先在扩展中绑定视频，再在桌面开始会话，可避免初次探测超时回退音频。'
