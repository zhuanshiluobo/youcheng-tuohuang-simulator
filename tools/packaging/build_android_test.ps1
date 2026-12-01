param(
    [string]$Unity = 'D:\2022.3.62f1c1\Editor\Unity.exe',
    [string]$Config = "$env:LOCALAPPDATA\NoMadCity\EOS\Crossplay-Test.json",
    [ValidateRange(1,2100000000)][int]$VersionCode = 968
)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path "$PSScriptRoot\..\..").Path
$env:NOMADCITY_ANDROID_VERSION_CODE = [string]$VersionCode
$releaseLabel = "R$env:NOMADCITY_ANDROID_VERSION_CODE"
$releaseDir = Join-Path $project "Builds\Android-$releaseLabel"
[void][IO.Directory]::CreateDirectory($releaseDir)
$env:NOMADCITY_ANDROID_OUTPUT = Join-Path $releaseDir "player-$releaseLabel.apk"
$env:NOMADCITY_ANDROID_EOS_CONFIG = [IO.Path]::GetTempFileName()
try {
    $cfg = Get-Content -LiteralPath $Config -Raw -Encoding UTF8 | ConvertFrom-Json
    $secret = ConvertTo-SecureString $cfg.ClientSecretDpapi
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
    try {
        $payload = [ordered]@{}
        foreach ($key in @('ProductName','ProductId','SandboxId','DeploymentId','ClientId')) { $payload[$key]=$cfg.$key }
        $payload.ClientSecret = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
        [IO.File]::WriteAllText($env:NOMADCITY_ANDROID_EOS_CONFIG, ($payload | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
        $secret.Dispose()
    }
    $log = Join-Path $project "Logs\android-$releaseLabel-build.log"
    $argsList = @('-batchmode','-quit','-projectPath', ('"'+$project+'"'),'-buildTarget','Android','-executeMethod','YC.Editor.AndroidTestBuild.Build','-logFile',('"'+$log+'"'))
    $result = Start-Process -FilePath $Unity -Wait -PassThru -WindowStyle Hidden -ArgumentList $argsList
    if ($result.ExitCode -ne 0) { throw "Unity 构建失败，退出码 $($result.ExitCode)。日志 $log" }
    if (!(Test-Path -LiteralPath $env:NOMADCITY_ANDROID_OUTPUT)) { throw 'Unity 未生成 APK。' }
} finally {
    [IO.File]::Delete($env:NOMADCITY_ANDROID_EOS_CONFIG)
}
$androidPlayer = Join-Path (Split-Path -Parent $Unity) 'Data\PlaybackEngines\AndroidPlayer'
$finalApk = Join-Path $releaseDir "游城拓荒-0.5.0-alpha-$releaseLabel-Android-arm64.apk"
& "$PSScriptRoot\sign_android_test.ps1" -InputApk $env:NOMADCITY_ANDROID_OUTPUT -OutputApk $finalApk -AndroidPlayer $androidPlayer
& "$PSScriptRoot\verify_android_eos_init.ps1" -Apk $finalApk -AndroidPlayer $androidPlayer
