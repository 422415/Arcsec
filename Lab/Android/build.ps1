# Run from Windows with JAVA_HOME (JDK 17+) and ANDROID_HOME (SDK platform 36).
param([string]$BuildTools="35.0.0", [ValidateRange(60,999)][int]$RendererRelease, [switch]$Trials, [switch]$RefreshTrial)
$ErrorActionPreference="Stop"
$key=Join-Path $PSScriptRoot 'bin\lab.p12'
$bt=Join-Path $env:ANDROID_HOME "build-tools\$BuildTools"
$api=Join-Path $env:ANDROID_HOME "platforms\android-36\android.jar"
$java=Join-Path $env:JAVA_HOME "bin"
function Invoke-ViewerTool {
    $program=$args[0]
    $more=$args[1..($args.Count-1)]
    & $program @more
    if($LASTEXITCODE -ne 0){throw "$program failed ($LASTEXITCODE)"}
}
function New-LabPackage([int]$Code,[string]$Name,[string]$Destination) {
    $renderer=$Code -gt 0
    $manifest=if($renderer){ 'Renderer.xml' }else{ 'AndroidManifest.xml' }
    $options=if($renderer){ @('--version-code',"$Code",'--version-name',$Name) }else{ @('-A','bin\assets') }
    # Remove stale classes from the package we ship.
    $package=Join-Path $PSScriptRoot 'bin\classes\org\arcsec\viewer'
    if(Test-Path -LiteralPath $package){
        Get-ChildItem -LiteralPath $package -Filter *.class -File |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName }
    }
    Invoke-ViewerTool "$bt\aapt2.exe" link -o bin\base.apk -I $api --manifest $manifest @options --custom-package org.arcsec.viewer --java bin\generated bin\resources.zip
    $exclude=if($renderer){@('NightActivity.java','NightThermals.java','NightPower.java','NightLink.java','LabPeer.java','RendererConnection.java','RendererInstall.java','Style.java')}else{@()}
    $build=if($renderer){$Code}else{580}
    $bundled=if($renderer){'false'}else{'true'}
    $shortRefresh=if($renderer -and $RendererRelease -and $RefreshTrial){'true'}else{'false'}
    "package org.arcsec.viewer; final class RendererBuild { static final int CODE=$build; static final boolean BUNDLED=$bundled; static final boolean REFRESH_TRIAL=$shortRefresh; }" | Set-Content -Encoding ascii bin\generated\org\arcsec\viewer\RendererBuild.java
    $sources=@(Get-ChildItem -Path src,bin\generated\org\arcsec\viewer -Filter *.java -File -Recurse | Where-Object { $_.Name -notin $exclude } | Select-Object -ExpandProperty FullName)
    Invoke-ViewerTool "$java\javac.exe" -encoding UTF-8 --release 17 -classpath $api -d bin\classes @sources
    $jar=if($renderer){'bin\renderer.jar'}else{'bin\viewer.jar'}
    Invoke-ViewerTool "$java\jar.exe" cf $jar -C bin\classes org/arcsec/viewer
    Invoke-ViewerTool "$bt\d8.bat" --release --lib $api --min-api 31 --output bin\dex $jar
    Invoke-ViewerTool "$java\jar.exe" uf bin\base.apk -C bin\dex classes.dex
    if(!$renderer){
        New-Item -ItemType Directory -Path bin\native\lib\arm64-v8a -Force | Out-Null
        Copy-Item -LiteralPath ..\transport\target\aarch64-linux-android\release\libarcsec_lab.so -Destination bin\native\lib\arm64-v8a
        Invoke-ViewerTool "$java\jar.exe" uf bin\base.apk -C bin\native lib/arm64-v8a/libarcsec_lab.so
    }
    Invoke-ViewerTool "$bt\zipalign.exe" -f 4 bin\base.apk bin\aligned.apk
    Invoke-ViewerTool "$bt\apksigner.bat" sign --ks $key --ks-pass env:ARCSEC_LAB_PASS --ks-key-alias lab --v4-signing-enabled false --out $Destination bin\aligned.apk
    Invoke-ViewerTool "$bt\apksigner.bat" verify $Destination
    Get-Item -LiteralPath $Destination | Select-Object Name,Length
}
Push-Location $PSScriptRoot
try {
    New-Item -ItemType Directory -Path bin,bin\assets,bin\generated\org\arcsec\viewer,bin\classes,bin\dex -Force | Out-Null
    if(!(Test-Path -LiteralPath $key)){
        if($RendererRelease){throw 'Original lab key required'}
        $env:ARCSEC_LAB_PASS=[guid]::NewGuid().ToString('N')
        ConvertTo-SecureString -String $env:ARCSEC_LAB_PASS -AsPlainText -Force | ConvertFrom-SecureString | Set-Content -LiteralPath "$key.dpapi"
        Invoke-ViewerTool "$java\keytool.exe" -genkeypair -alias lab -keyalg RSA -keysize 3072 -dname 'CN=Arcsec Overnight Lab' -keystore $key -validity 3650 '-storepass:env' ARCSEC_LAB_PASS
    }else{
        $password=Get-Content -LiteralPath "$key.dpapi" | ConvertTo-SecureString
        $env:ARCSEC_LAB_PASS=[Net.NetworkCredential]::new('lab',$password).Password
    }
    Invoke-ViewerTool "$bt\aapt2.exe" compile --dir res -o bin\resources.zip
    $inputFiles=@(Get-ChildItem -Path aidl -Recurse -Filter *.aidl | Select-Object -ExpandProperty FullName)
    Invoke-ViewerTool "$bt\aidl.exe" --lang=java "-p$env:ANDROID_HOME\platforms\android-36\framework.aidl" "-I$PSScriptRoot\aidl" "-o$PSScriptRoot\bin\generated" @inputFiles
    if(!$RendererRelease){
        New-LabPackage 599 '0.60.0-setup' bin\assets\setup.apk
        New-LabPackage 600 '0.60.0' bin\assets\check.apk
        New-LabPackage 0 '0.57.1' bin\Arcsec-Overnight-Lab-0.57.1.apk
        if($Trials){
            foreach($trial in 53..57){
                New-LabPackage ($trial*10) "0.$trial.0" "bin\renderer-$($trial*10).apk"
            }
        }
    }else{
        New-LabPackage ($RendererRelease*10) "0.$RendererRelease.0" "bin\renderer-$($RendererRelease*10).apk"
    }
} finally {
    $env:ARCSEC_LAB_PASS=$null
    Pop-Location
}
