param([Parameter(Mandatory)][string]$Apk, [Parameter(Mandatory)][string]$AndroidPlayer)
$ErrorActionPreference = 'Stop'
$analyzer = Get-ChildItem -LiteralPath (Join-Path $AndroidPlayer 'SDK\cmdline-tools') -Recurse -Filter apkanalyzer.bat -File | Select-Object -First 1
if (!$analyzer) { throw '找不到 Android SDK 的 apkanalyzer。' }
$previousJava = $env:JAVA_HOME
try {
    $env:JAVA_HOME = Join-Path $AndroidPlayer 'OpenJDK'
    $code = (& $analyzer.FullName dex code --class com.zhuanshiluobo.nomadcity.EosAndroidBootstrap $Apk) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'APK 中缺少 EOS 安卓启动类。' }
    $method = [regex]::Match($code, '(?ms)^\.method [^\r\n]*\binitialize\(Landroid/app/Activity;\)V.*?^\.end method').Value
    $load = $method.IndexOf('Ljava/lang/System;->loadLibrary(Ljava/lang/String;)V', [StringComparison]::Ordinal)
    $init = $method.IndexOf('Lcom/epicgames/mobile/eossdk/EOSSDK;->init(Landroid/app/Activity;)V', [StringComparison]::Ordinal)
    if ($method -notmatch 'const-string(?:/jumbo)? [^\r\n]*"EOSSDK"' -or $load -lt 0 -or $init -le $load) {
        throw 'APK 内的 EOS 初始化顺序不正确。'
    }
    Write-Output '已核对成品 DEX：Java 先加载 EOSSDK 原生库，再初始化 EOS 安卓组件。'
}
finally {
    $env:JAVA_HOME = $previousJava
}
