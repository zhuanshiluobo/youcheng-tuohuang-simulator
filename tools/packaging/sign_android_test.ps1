param([Parameter(Mandatory)][string]$InputApk,[Parameter(Mandatory)][string]$OutputApk,[Parameter(Mandatory)][string]$AndroidPlayer)
$ErrorActionPreference='Stop'
$signingDir = Join-Path $env:LOCALAPPDATA 'NoMadCity\AndroidSigning'
[void][IO.Directory]::CreateDirectory($signingDir)
$keystore = Join-Path $signingDir 'NoMadCity-test.p12'
$passFile = Join-Path $signingDir 'NoMadCity-test.dpapi'
$keytool = Join-Path $AndroidPlayer 'OpenJDK\bin\keytool.exe'
$java = Join-Path $AndroidPlayer 'OpenJDK\bin\java.exe'
$toolsDir=Get-ChildItem -LiteralPath (Join-Path $AndroidPlayer 'SDK\build-tools') -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'lib\apksigner.jar') } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$signer = Join-Path $toolsDir.FullName 'lib\apksigner.jar'
if (!(Test-Path -LiteralPath $InputApk)) { throw '找不到待签名 APK。' }
if (!(Test-Path -LiteralPath $passFile)) {
    if (Test-Path -LiteralPath $keystore) { throw '已有群测签名密钥，缺少对应的本机口令文件。' }
    $bytes=New-Object byte[] 32
    $rng=[Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally {$rng.Dispose()}
    $secure=ConvertTo-SecureString ([Convert]::ToBase64String($bytes)) -AsPlainText -Force
    [IO.File]::WriteAllText($passFile, (ConvertFrom-SecureString $secure))
    $secure.Dispose()
}
$secure=ConvertTo-SecureString ([IO.File]::ReadAllText($passFile))
$ptr=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try {
    $env:NOMADCITY_SIGNING_PASS=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    if (!(Test-Path -LiteralPath $keystore)) {
        & $keytool -genkeypair -alias nomadcity-test -keyalg RSA -keysize 3072 -validity 10000 -dname 'CN=NoMadCity Closed Test' -storetype PKCS12 -keystore $keystore -storepass:env NOMADCITY_SIGNING_PASS
        if ($LASTEXITCODE -ne 0) { throw '生成群测签名失败。' }
    }
    & $java -jar $signer sign --ks $keystore --ks-key-alias nomadcity-test --ks-pass env:NOMADCITY_SIGNING_PASS --v4-signing-enabled false --out $OutputApk $InputApk
    if ($LASTEXITCODE -ne 0) { throw 'APK 签名失败。' }
    & $java -jar $signer verify --verbose --print-certs $OutputApk
    if ($LASTEXITCODE -ne 0) { throw 'APK 签名校验失败。' }
} finally {
    [Environment]::SetEnvironmentVariable('NOMADCITY_SIGNING_PASS',$null,'Process')
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
    $secure.Dispose()
}
