# Arcsec Overnight Lab

The `experimental` branch contains the opt-in, view-only motion test. The paired Windows station runs a synthetic 1080p60 HEVC source with automatic quality. Android sends round reports back to the paired station. The Lab controller, test renderer and Windows worker have independent versions. A change of profile can reuse the same binaries.

## Comparing trials

Keep each trial small. Record the worker version, renderer code and intended change in its commit. Confirm the actual build, active profile and display rate from completed rounds. Compare like runs at the same refresh rate and track rendered FPS, 50 ms and 100 ms gaps per minute, longest freeze and receipt-to-Surface p95. The target is at least 59 rendered FPS with fewer long pauses and low latency.

Promote individual changes to `main` after repeatable improvement and passing product checks. Keep the Lab harness and experimental update channel here. Keep device identities, setup codes, signing material, station files, binaries and raw reports local.

## Building from source

Use an x64 Visual Studio developer PowerShell at the repository root. Follow the [Windows build instructions](../README.md) to generate the shader headers in `native-build`. The Lab needs .NET 10, Rust with the `aarch64-linux-android` target, the Android NDK, JDK 17 or later, Android SDK 36 and build tools 35. Set `ANDROID_NDK_HOME`, `ANDROID_HOME` and `JAVA_HOME`.

Build the transport and apply the motion patch to a disposable copy of the native source. The regular desktop capture library must never be distributed with the Lab.

```powershell
.\Lab\transport\build.ps1
New-Item -ItemType Directory -Force Lab/bin/Native,Lab/bin/station
Copy-Item -LiteralPath Native/GpuVideo.cpp -Destination Lab/bin/Native/GpuVideo.cpp
git apply --directory=Lab/bin Lab/Native/motion.patch
if ($LASTEXITCODE) { throw 'Motion patch failed' }
cl /nologo /std:c++20 /O2 /EHsc /MT /LD /FoLab\bin\gpu.obj /Inative-build /INative /D_WIN32_WINNT=0x0A00 Lab\bin\Native\GpuVideo.cpp /link /IMPLIB:Lab\bin\gpu.lib /OUT:Lab\bin\station\ArcsecGpu.dll d3d11.lib dxgi.lib mfplat.lib mfuuid.lib wmcodecdspuuid.lib strmiids.lib ole32.lib oleaut32.lib user32.lib windowsapp.lib gdi32.lib
Get-FileHash Lab/bin/station/ArcsecGpu.dll -Algorithm SHA256
```

The worker checks the SHA-256 of the motion library against `MotionHash` in `Program.cs`. A local rebuild can produce a different hash. Verify the synthetic source and its build before pinning your own local motion library. Keep the hash check enabled.

```powershell
dotnet publish Lab/Night.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o Lab/bin/station
Copy-Item -LiteralPath Lab/transport/target/release/arcsec_lab.dll -Destination Lab/bin/station
.\Lab\Android\build.ps1
.\Lab\Android\build.ps1 -RendererRelease 66
python Lab/transport/check_station.py --renderer 66
```

The Android build creates a local signing key under `Lab/Android/bin` on first use. Keep the key private and use the same signer for the controller and renderer. The example uses renderer code 660. A new update requires a higher version and consent in the controller. The station check uses a disposable pairing, a supported GPU and Internet access. It does not use a saved device.
