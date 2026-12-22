$ErrorActionPreference='Stop'
$ndk=(Resolve-Path "$env:ANDROID_NDK_HOME/toolchains/llvm/prebuilt/windows-x86_64/bin").Path
$env:AR_aarch64_linux_android="$ndk\llvm-ar.exe"
$env:CC_aarch64_linux_android="$ndk\aarch64-linux-android31-clang.cmd"
$env:CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER=$env:CC_aarch64_linux_android
Push-Location $PSScriptRoot
try{
    & cargo.exe build --release --locked -j 6
    if($LASTEXITCODE){throw 'Windows transport build failed'}
    & cargo.exe build --release --locked --target aarch64-linux-android -j 6
    if($LASTEXITCODE){throw 'Android transport build failed'}
}finally{Pop-Location}
