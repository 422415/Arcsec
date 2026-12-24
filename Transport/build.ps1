# Build the Windows desktop bridge and Android arm64 library with the same lockfile.
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try {
    $ndk=(Resolve-Path "$env:ANDROID_NDK_HOME/toolchains/llvm/prebuilt/windows-x86_64/bin").Path
    $env:AR_aarch64_linux_android="$ndk\llvm-ar.exe"
    $env:CC_aarch64_linux_android="$ndk\aarch64-linux-android31-clang.cmd"
    $env:CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER=$env:CC_aarch64_linux_android
    $target=if($env:CARGO_TARGET_DIR){$env:CARGO_TARGET_DIR}else{'target'}
    New-Item -ItemType Directory -Path bin -Force | Out-Null
    cargo.exe build --release --locked -j 6
    if($LASTEXITCODE){throw 'Windows transport build failed'}
    Copy-Item -LiteralPath "$target\release\arcsec_net.dll" -Destination bin
    cargo.exe build --release --locked --target aarch64-linux-android -j 6
    if($LASTEXITCODE){throw 'Android transport build failed'}
    Copy-Item -LiteralPath "$target\aarch64-linux-android\release\libarcsec_net.so" -Destination bin
} finally {Pop-Location}
