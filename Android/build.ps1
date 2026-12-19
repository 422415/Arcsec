# Run from Windows with JAVA_HOME (JDK 17+) and ANDROID_HOME (SDK platform 36).
param([string]$BuildTools="35.0.0")
$ErrorActionPreference="Stop"
$bt=Join-Path $env:ANDROID_HOME "build-tools\$BuildTools"
$api=Join-Path $env:ANDROID_HOME "platforms\android-36\android.jar"
$java=Join-Path $env:JAVA_HOME "bin"
function Invoke-ViewerTool {
    $program=$args[0]
    $more=$args[1..($args.Count-1)]
    & $program @more
    if($LASTEXITCODE -ne 0){throw "$program failed ($LASTEXITCODE)"}
}
Push-Location $PSScriptRoot
try {
    New-Item -ItemType Directory -Path bin,bin\generated,bin\classes,bin\dex -Force | Out-Null
    # jar includes the entire classes directory, including any removed Java types.
    $package=Join-Path $PSScriptRoot 'bin\classes\org\lanshare\viewer'
    if(Test-Path -LiteralPath $package){
        Get-ChildItem -LiteralPath $package -Filter *.class -File |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName }
    }
    Invoke-ViewerTool "$bt\aapt2.exe" compile --dir res -o bin\resources.zip
    Invoke-ViewerTool "$bt\aapt2.exe" link -o bin\base.apk -I $api --manifest AndroidManifest.xml --java bin\generated bin\resources.zip
    $sources=@(Get-ChildItem -Path src,bin\generated -Filter *.java -File -Recurse | Select-Object -ExpandProperty FullName)
    Invoke-ViewerTool "$java\javac.exe" -encoding UTF-8 --release 17 -classpath $api -d bin\classes @sources
    Invoke-ViewerTool "$java\jar.exe" cf bin\viewer.jar -C bin\classes .
    Invoke-ViewerTool "$bt\d8.bat" --release --lib $api --min-api 31 --output bin\dex bin\viewer.jar
    Invoke-ViewerTool "$java\jar.exe" uf bin\base.apk -C bin\dex classes.dex
    Invoke-ViewerTool "$bt\zipalign.exe" -f 4 bin\base.apk bin\aligned.apk
    if(!(Test-Path -LiteralPath bin\preview.p12)){
        Invoke-ViewerTool "$java\keytool.exe" -genkeypair -alias preview -keyalg RSA -keysize 2048 -dname 'CN=LAN Share Local Preview' -keystore bin\preview.p12 -validity 3650 -storepass android
    }
    Invoke-ViewerTool "$bt\apksigner.bat" sign --ks bin\preview.p12 --ks-pass pass:android --ks-key-alias preview --out bin\LAN-Share-Viewer.apk bin\aligned.apk
    Invoke-ViewerTool "$bt\apksigner.bat" verify --verbose bin\LAN-Share-Viewer.apk
    Get-Item -LiteralPath bin\LAN-Share-Viewer.apk | Select-Object Name,Length
} finally { Pop-Location }
