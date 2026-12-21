param(
  [Parameter(Mandatory=$true)][string]$InputApk,
  [Parameter(Mandatory=$true)][string]$OutputApk,
  [string]$AndroidSdk = 'C:/Android/Sdk'
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security
$signingHome=Join-Path $env:LOCALAPPDATA 'TIALLA/Signing/LATIA-Agent'
New-Item -ItemType Directory -Path $signingHome -Force | Out-Null
$keyFile=Join-Path $signingHome 'release.jks'
$passwordFile=Join-Path $signingHome 'release-password.dpapi'
if(!(Test-Path -LiteralPath $passwordFile)){
  if(Test-Path -LiteralPath $keyFile){throw 'Existing release key has no matching credential; refusing to replace it'}
  $random=New-Object byte[] 48
  [Security.Cryptography.RandomNumberGenerator]::Fill($random)
  $password=[Convert]::ToBase64String($random)
  $encrypted=[Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($password),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
  [IO.File]::WriteAllBytes($passwordFile,$encrypted)
}else{
  $password=[Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($passwordFile),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser))
}
$previous=$env:LATIA_SIGNING_PASSWORD
try{
  $env:LATIA_SIGNING_PASSWORD=$password
  if(!(Test-Path -LiteralPath $keyFile)){
    & keytool -genkeypair -keystore $keyFile -storepass:env LATIA_SIGNING_PASSWORD -keypass:env LATIA_SIGNING_PASSWORD -alias latia-release -keyalg RSA -keysize 4096 -validity 10000 -dname 'CN=TIALLA Games,O=TIALLA'
    if($LASTEXITCODE -ne 0){throw 'Release key creation failed'}
  }
  $signer=Join-Path $AndroidSdk 'build-tools/36.0.0/lib/apksigner.jar'
  & java -jar $signer sign --ks $keyFile --ks-key-alias latia-release --ks-pass env:LATIA_SIGNING_PASSWORD --key-pass env:LATIA_SIGNING_PASSWORD --out $OutputApk $InputApk
  if($LASTEXITCODE -ne 0){throw 'Release APK signing failed'}
  & java -jar $signer verify --verbose --print-certs $OutputApk
  if($LASTEXITCODE -ne 0){throw 'Release APK signature verification failed'}
}finally{
  $env:LATIA_SIGNING_PASSWORD=$previous
  $password=$null
}
