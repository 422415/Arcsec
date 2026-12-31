#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#ifndef NTDDI_VERSION
#define NTDDI_VERSION 0x0A000000
#endif
#include <windows.h>
#include <d3d11.h>
#include <d3d11_4.h>
#include <dxgi1_5.h>
#include <winternl.h>
#include <d3dkmthk.h>
#pragma comment(lib, "gdi32.lib")
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mftransform.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
#include <algorithm>
#include <bitset>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <memory>
#include "AjiLive.h"
#include "DecoderBackpressure.h"
#include "EncoderTrace.h"
#include "PresentationTimeout.h"
#include "StillText.h"
#include "WindowsCapture.h"
#include <new>
#include <utility>
#include <vector>

using Microsoft::WRL::ComPtr;
#define TRY(call) do { const HRESULT lan_hr_ = (call); if (FAILED(lan_hr_)) return lan_hr_; } while (false)

namespace {
constexpr UINT MaxWidth = 1920, MaxHeight = 1080, MaxPacket = 4 * 1024 * 1024, MaxFps = 120;
constexpr UINT MaxHevcWidth = 3840, MaxHevcHeight = 2160;

struct Apartment {
    HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
};
struct MediaFoundation {
    CO_MTA_USAGE_COOKIE worker{};
    HRESULT result = CoIncrementMTAUsage(&worker);
    MediaFoundation() { if (SUCCEEDED(result)) result = MFStartup(MF_VERSION, MFSTARTUP_LITE); }
    ~MediaFoundation() {
        if (SUCCEEDED(result)) MFShutdown();
        if (worker) CoDecrementMTAUsage(worker);
    }
};

struct Device {
    ComPtr<ID3D11Device> d3d;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IMFDXGIDeviceManager> manager;

    static bool Matches(ID3D11Device* device, IDXGIAdapter1* selected) {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> previous;
        DXGI_ADAPTER_DESC a{}, b{};
        return device && selected && device->GetDeviceRemovedReason() == S_OK &&
            SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(dxgi.GetAddressOf()))) &&
            SUCCEEDED(dxgi->GetAdapter(&previous)) && SUCCEEDED(previous->GetDesc(&a)) &&
            SUCCEEDED(selected->GetDesc(&b)) && a.AdapterLuid.HighPart == b.AdapterLuid.HighPart &&
            a.AdapterLuid.LowPart == b.AdapterLuid.LowPart;
    }

    HRESULT Create(IDXGIAdapter1* adapter = nullptr, ID3D11Device* previous = nullptr) {
        if (Matches(previous, adapter)) {
            d3d = previous;
            d3d->GetImmediateContext(&context);
        } else {
            TRY(D3D11CreateDevice(adapter, adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE,
                nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
                nullptr, 0, D3D11_SDK_VERSION, &d3d, nullptr, &context));
        }
        ComPtr<ID3D11Multithread> multithread;
        if (SUCCEEDED(context.As(&multithread))) multithread->SetMultithreadProtected(TRUE);
        UINT token;
        TRY(MFCreateDXGIDeviceManager(&token, &manager));
        return manager->ResetDevice(d3d.Get(), token);
    }

    HRESULT Texture(UINT width, UINT height, DXGI_FORMAT format, D3D11_USAGE usage,
        UINT bind, ComPtr<ID3D11Texture2D>& texture) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = format;
        desc.Usage = usage;
        desc.BindFlags = bind;
        desc.CPUAccessFlags = usage == D3D11_USAGE_STAGING ? D3D11_CPU_ACCESS_READ : 0;
        return d3d->CreateTexture2D(&desc, nullptr, texture.ReleaseAndGetAddressOf());
    }
};

struct Converter {
    ComPtr<ID3D11VideoDevice> device;
    ComPtr<ID3D11VideoContext> context;
    ComPtr<ID3D11VideoProcessorEnumerator> enumeration;
    ComPtr<ID3D11VideoProcessor> processor;

    HRESULT Create(Device& gpu, UINT inWidth, UINT inHeight, UINT outWidth, UINT outHeight, UINT fps,
        DXGI_FORMAT inFormat, DXGI_FORMAT outFormat) {
        TRY(gpu.d3d.As(&device));
        TRY(gpu.context.As(&context));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputFrameRate = desc.OutputFrameRate = DXGI_RATIONAL{fps, 1};
        desc.InputWidth = inWidth;
        desc.InputHeight = inHeight;
        desc.OutputWidth = outWidth;
        desc.OutputHeight = outHeight;
        desc.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        TRY(device->CreateVideoProcessorEnumerator(&desc, enumeration.ReleaseAndGetAddressOf()));
        UINT inputFlags = 0, outputFlags = 0;
        TRY(enumeration->CheckVideoProcessorFormat(inFormat, &inputFlags));
        TRY(enumeration->CheckVideoProcessorFormat(outFormat, &outputFlags));
        if (!(inputFlags & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT)
            || !(outputFlags & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) return MF_E_INVALIDMEDIATYPE;
        TRY(device->CreateVideoProcessor(enumeration.Get(), 0, processor.ReleaseAndGetAddressOf()));
        RECT src{0, 0, static_cast<LONG>(inWidth), static_cast<LONG>(inHeight)};
        RECT dst{0, 0, static_cast<LONG>(outWidth), static_cast<LONG>(outHeight)};
        context->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        context->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        context->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &src);
        context->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &dst);
        context->VideoProcessorSetOutputTargetRect(processor.Get(), TRUE, &dst);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{}, yuv{};
        yuv.YCbCr_Matrix = 1; // BT.709
        yuv.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        if (inFormat == DXGI_FORMAT_AYUV) {
            yuv.YCbCr_Matrix = 0; // NVENC packed RGB to limited-range BT.601.
        }
        const bool encode = outFormat == DXGI_FORMAT_NV12;
        if (inFormat == DXGI_FORMAT_B8G8R8A8_UNORM && outFormat == DXGI_FORMAT_B8G8R8A8_UNORM) {
            context->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &rgb);
            context->VideoProcessorSetOutputColorSpace(processor.Get(), &rgb);
            return S_OK;
        }
        context->VideoProcessorSetStreamColorSpace(processor.Get(), 0, encode ? &rgb : &yuv);
        context->VideoProcessorSetOutputColorSpace(processor.Get(), encode ? &yuv : &rgb);
        return S_OK;
    }

    HRESULT Blit(ID3D11Texture2D* from, UINT arraySlice, ID3D11Texture2D* to,
        EncoderTrace* trace = nullptr, TraceInput* row = nullptr) {
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC input{};
        input.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        input.Texture2D.ArraySlice = arraySlice;
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC output{};
        output.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorInputView> source;
        ComPtr<ID3D11VideoProcessorOutputView> target;
        TRY(device->CreateVideoProcessorInputView(from, enumeration.Get(), &input, &source));
        TRY(device->CreateVideoProcessorOutputView(to, enumeration.Get(), &output, &target));
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = source.Get();
        auto* timer = row ? trace->StartGpu(row->gpuBlitUs) : nullptr;
        if (row) row->blit = EncoderTrace::Now();
        HRESULT hr = context->VideoProcessorBlt(processor.Get(), target.Get(), 0, 1, &stream);
        if (row) row->converted = EncoderTrace::Now();
        if (timer) trace->EndGpu(timer);
        return hr;
    }
};

HRESULT VideoType(REFGUID subtype, UINT width, UINT height, UINT fps, ComPtr<IMFMediaType>& type) {
    TRY(MFCreateMediaType(type.ReleaseAndGetAddressOf()));
    TRY(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    TRY(type->SetGUID(MF_MT_SUBTYPE, subtype));
    TRY(MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height));
    TRY(MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, fps, 1));
    TRY(MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    TRY(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    // Match the D3D11 RGB-to-NV12 conversion even for small desktops,
    // where a receiver might otherwise select the SD color matrix.
    TRY(type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709));
    TRY(type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235));
    TRY(type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709));
    TRY(type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709));
    return S_OK;
}

struct Transform {
    ComPtr<IMFTransform> codec;
    DWORD inputId = 0, outputId = 0;

    HRESULT FindStreamIds() {
        inputId = outputId = 0;
        const HRESULT result = codec->GetStreamIDs(1, &inputId, 1, &outputId);
        return result == E_NOTIMPL ? S_OK : result;
    }

    HRESULT Start() {
        TRY(codec->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        return codec->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }

    HRESULT Output(ComPtr<IMFSample>& sample) {
        sample.Reset();
        MFT_OUTPUT_STREAM_INFO info{};
        TRY(codec->GetOutputStreamInfo(outputId, &info));
        if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
            if (info.cbSize == 0 || info.cbSize > MaxPacket) return MF_E_BUFFERTOOSMALL;
            ComPtr<IMFMediaBuffer> memory;
            TRY(MFCreateAlignedMemoryBuffer(info.cbSize, info.cbAlignment ? info.cbAlignment - 1 : 0, &memory));
            TRY(MFCreateSample(&sample));
            TRY(sample->AddBuffer(memory.Get()));
        }
        MFT_OUTPUT_DATA_BUFFER data{};
        data.dwStreamID = outputId;
        data.pSample = sample.Get();
        DWORD status = 0;
        HRESULT result = codec->ProcessOutput(0, 1, &data, &status);
        if (data.pEvents) data.pEvents->Release();
        if (data.pSample != sample.Get()) sample.Attach(data.pSample);
        return result;
    }
};

HRESULT FindOutput(const wchar_t* name, ComPtr<IDXGIAdapter1>& adapter, ComPtr<IDXGIOutput1>& output) {
    ComPtr<IDXGIFactory1> factory;
    TRY(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    for (UINT a = 0; factory->EnumAdapters1(a, adapter.ReleaseAndGetAddressOf()) == S_OK; ++a) {
        for (UINT o = 0; ; ++o) {
            ComPtr<IDXGIOutput> current;
            if (adapter->EnumOutputs(o, &current) != S_OK) break;
            DXGI_OUTPUT_DESC desc{};
            MONITORINFO monitor{sizeof(monitor)};
            if (SUCCEEDED(current->GetDesc(&desc)) && desc.AttachedToDesktop
                && GetMonitorInfoW(desc.Monitor, &monitor)
                && (name ? _wcsicmp(name, desc.DeviceName) == 0 : (monitor.dwFlags & MONITORINFOF_PRIMARY) != 0)) {
                if (desc.Rotation != DXGI_MODE_ROTATION_IDENTITY) return DXGI_ERROR_UNSUPPORTED;
                return current.As(&output);
            }
        }
    }
    return DXGI_ERROR_NOT_FOUND;
}

HRESULT CopySample(IMFSample* sample, BYTE* destination, UINT capacity, UINT* written) {
    ComPtr<IMFMediaBuffer> buffer;
    TRY(sample->ConvertToContiguousBuffer(&buffer));
    BYTE* source = nullptr;
    DWORD length = 0;
    TRY(buffer->Lock(&source, nullptr, &length));
    if (length && length <= capacity) std::memcpy(destination, source, length);
    buffer->Unlock();
    if (!length || length > capacity) return MF_E_BUFFERTOOSMALL;
    *written = length;
    return S_OK;
}

HRESULT TryCodecSetting(ICodecAPI* api, const GUID& property, DWORD setting, bool boolean = false) {
    VARIANT value{};
    value.vt = boolean ? VT_BOOL : VT_UI4;
    if (boolean) value.boolVal = setting ? VARIANT_TRUE : VARIANT_FALSE;
    else value.ulVal = setting;
    return api->SetValue(&property, &value);
}

enum class EncoderStage : UINT {
    Com = 1, MediaFoundation, Display, CaptureDevice, Capture, Conversion, Enumeration,
    Activation, Unlock, Streams, DeviceManager, OutputFormat, InputFormat, Start
};

#include "MixedText.h"
#include "DesktopScroll.h"
#include "CompareDesktopCode.h"

struct Encoder {
    std::unique_ptr<DesktopScroll::Capture> scroll;
    bool scrollUnavailable = false, preparedDesktop = false;
    LONGLONG nextScroll = 60;
    bool trackScrollVideo = false;
    std::unique_ptr<MixedText::Capture> mixed;
    bool mixedUnavailable = false;
    AjiLiveModule live;
    aji_live_encoder* hevc{};
    ~Encoder() {
        graphicsCapture.reset();
        if (hevc) live.api->destroy_encoder(hevc);
        if (gpu.context) {
            events.Reset();
            transform.codec.Reset();
            // A listener may retain the device, never the prior stream's bindings.
            gpu.context->ClearState();
            gpu.context->Flush();
        }
    }
    MediaFoundation media;
    Device gpu;
    Converter convert;
    Converter reduceRefresh, expandRefresh;
    ComPtr<ID3D11Texture2D> refreshPixels;
    UINT targetBitrate = 0;
    Transform transform;
    ComPtr<IDXGIOutputDuplication> duplication;
    std::unique_ptr<WindowsCapture> graphicsCapture;
    UINT idleFrames = 0;
    std::chrono::milliseconds IdleRefresh() const {
        // First allow a settled preview receipt, then its one refinement.
        // Continue at the normal idle rate once a picture is confirmed.
        return std::chrono::milliseconds(idleFrames < 2 ? 80 : 250);
    }
    std::chrono::steady_clock::time_point lastGraphicsInput{};
    std::chrono::steady_clock::time_point nextScrollSlot{};
    // Admit an already available WGC surface slightly before the slot.
    // ProcessInput and the timer wake consume part of the 8.33 ms budget.
    static constexpr auto scrollLead = std::chrono::microseconds(500);
    bool scrollSubmitted = false;
    UINT graphicsInputsInFlight = 0;
    // Capture-thread counts since the last output. An arrival alone does
    // not prove a pixel changed. Reuse the existing GPU comparison results.
    struct SourceCounts {
        UINT arrivals = 0, taken = 0, empty = 0, repeats = 0, samples = 0, changes = 0, late = 0;
    } sourceCounts;
    ComPtr<ID3D11Texture2D> returnRows;
    ComPtr<ID3D11Texture2D> stillPixels;
    bool rowsPending = false;
    bool probePending = false, settling = false;
    std::chrono::steady_clock::time_point nextProbe{};
    bool sparseVideo = false;
    ComPtr<ID3D11Texture2D> desktop;
    ComPtr<IMFMediaEventGenerator> events;
    using TimerHandle = std::unique_ptr<void, decltype(&CloseHandle)>;
    TimerHandle pollTimer{nullptr, CloseHandle};
    UINT width = 0, height = 0, desktopWidth = 0, desktopHeight = 0;
    LONGLONG duration = 0, nextTime = 0, refreshTime = -1;
    UINT requests = 0, outputs = 0;
    bool pollTimerTried = false;
    bool main420 = false;
    bool internet = false;
    bool skippedIdle = false;
    // Match capture to the MFT output by presentation timestamp, not poll order.
    using Clock = std::chrono::steady_clock;
    struct FrameStamp { LONGLONG pts = -1; Clock::time_point start, captured; };
    FrameStamp stamps[16]{};
    UINT frameTiming = 0;
    static UINT Tenths(Clock::duration value) {
        return static_cast<UINT>(std::min<LONGLONG>(65535,
            std::chrono::duration_cast<std::chrono::microseconds>(value).count() / 100));
    }
    bool haveDesktop = false, sentFirst = false, separatePointer = false;
    std::unique_ptr<EncoderTrace> trace;

    HRESULT SetSize(UINT maxWidth, UINT maxHeight) {
        const double ratio = std::min({1.0, double(maxWidth) / desktopWidth, double(maxHeight) / desktopHeight});
        width = static_cast<UINT>(desktopWidth * ratio) & ~1U;
        height = static_cast<UINT>(desktopHeight * ratio) & ~1U;
        return width < 128 || height < 128 ? MF_E_INVALIDMEDIATYPE : S_OK;
    }

    HRESULT Init(UINT fps, UINT bitrate, bool useWindowsCapture, EncoderStage& stage, const wchar_t* display,
                 bool useHevc, UINT maxWidth, UINT maxHeight, ID3D11Device* previous) {
        stage = EncoderStage::MediaFoundation;
        TRY(media.result);
        stage = EncoderStage::Display;
        ComPtr<IDXGIAdapter1> adapter;
        ComPtr<IDXGIOutput1> output;
        TRY(FindOutput(display, adapter, output));
        stage = EncoderStage::CaptureDevice;
        TRY(gpu.Create(adapter.Get(), previous));
        trace = EncoderTrace::Open(gpu.d3d.Get(), gpu.context.Get(), useWindowsCapture);
        stage = EncoderStage::Capture;
        if (useWindowsCapture) {
            graphicsCapture.reset(new (std::nothrow) WindowsCapture);
            if (!graphicsCapture) return E_OUTOFMEMORY;
            TRY(graphicsCapture->Open(gpu.d3d.Get(), output.Get(), desktopWidth, desktopHeight,
                trace ? std::move(trace->wgcArrivals) : nullptr, fps, !useHevc));
        } else {
            TRY(output->DuplicateOutput(gpu.d3d.Get(), &duplication));
            DXGI_OUTDUPL_DESC desc{};
            duplication->GetDesc(&desc);
            desktopWidth = desc.ModeDesc.Width;
            desktopHeight = desc.ModeDesc.Height;
        }
        if (!desktopWidth || !desktopHeight || desktopWidth > 8192 || desktopHeight > 8192)
            return MF_E_INVALIDMEDIATYPE;
        TRY(SetSize(maxWidth, maxHeight));
        // libaji uses a 1/fps time base. Media Foundation uses 100 ns units.
        duration = useHevc ? 1 : 10000000LL / fps;
        trackScrollVideo = fps == 60;
        // The WGC comparison reads this texture as an SRV. The video
        // processor also requires a render-target or decoder bind when
        // converting H.264 or fitting a desktop into a smaller HEVC stream.
        UINT bind = internet ? D3D11_BIND_SHADER_RESOURCE : 0;
        if (useWindowsCapture) {
            bind = D3D11_BIND_SHADER_RESOURCE;
            if (!useHevc || width != desktopWidth || height != desktopHeight)
                bind |= D3D11_BIND_RENDER_TARGET;
        }
        TRY(gpu.Texture(desktopWidth, desktopHeight, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT,
            bind, desktop));
        stage = EncoderStage::Conversion;
        if (useHevc) {
            if (width != desktopWidth || height != desktopHeight)
                TRY(convert.Create(gpu, desktopWidth, desktopHeight, width, height, fps,
                    DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_B8G8R8A8_UNORM));
            stage = EncoderStage::Activation;
            TRY(live.Open());
            return live.api->create_encoder(gpu.d3d.Get(), width, height, fps, bitrate, &hevc);
        }
        return StartMediaEncoder(fps, bitrate, stage);
    }

    HRESULT StartMediaEncoder(UINT fps, UINT bitrate, EncoderStage& stage) {
        TRY(convert.Create(gpu, desktopWidth, desktopHeight, width, height, fps,
            DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_NV12));

        // Soften fine detail on the forced recovery input to limit the
        // burst at low bitrates. The next prediction uses the original
        // desktop and the coded size stays at 1080p throughout.
        targetBitrate = bitrate;
        if (internet && main420 && fps >= 50 && width == 1920 && height == 1080 &&
            desktopWidth == width && desktopHeight == height) {
            constexpr UINT w = 1600, h = 900;
            constexpr auto rgb = DXGI_FORMAT_B8G8R8A8_UNORM;
            if (SUCCEEDED(reduceRefresh.Create(gpu, width, height, w, h, fps, rgb, rgb)) &&
                SUCCEEDED(expandRefresh.Create(gpu, w, h, width, height, fps, rgb, DXGI_FORMAT_NV12))) {
                gpu.Texture(w, h, rgb, D3D11_USAGE_DEFAULT,
                    D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, refreshPixels);
            }
        }
        ComPtr<IMFMediaType> input, outputType;
        TRY(VideoType(MFVideoFormat_NV12, width, height, fps, input));
        const auto subtype = main420 ? MFVideoFormat_HEVC : MFVideoFormat_H264;
        TRY(VideoType(subtype, width, height, fps, outputType));
        TRY(outputType->SetUINT32(MF_MT_AVG_BITRATE, bitrate));
        TRY(outputType->SetUINT32(MF_MT_MPEG2_PROFILE, main420 ?
            UINT(eAVEncH265VProfile_Main_420_8) : UINT(eAVEncH264VProfile_Base)));
        MFT_REGISTER_TYPE_INFO from{MFMediaType_Video, MFVideoFormat_NV12};
        MFT_REGISTER_TYPE_INFO to{MFMediaType_Video, subtype};
        stage = EncoderStage::Enumeration;
        IMFActivate** choices = nullptr;
        UINT32 count = 0;
        TRY(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &from, &to, &choices, &count));
        HRESULT result = MF_E_TOPO_CODEC_NOT_FOUND;
        for (UINT i = 0; i < count; ++i) {
            if (FAILED(result)) {
                EncoderStage attempt = EncoderStage::Activation;
                const HRESULT candidate = TryEncoder(choices[i], input.Get(), outputType.Get(), fps, attempt);
                if (SUCCEEDED(candidate) || attempt >= stage) {
                    result = candidate;
                    stage = attempt;
                }
                if (FAILED(candidate)) {
                    events.Reset();
                    transform.codec.Reset();
                    choices[i]->ShutdownObject();
                }
            }
            choices[i]->Release();
        }
        CoTaskMemFree(choices);
        return result;
    }

    HRESULT TryEncoder(IMFActivate* activation, IMFMediaType* in, IMFMediaType* out, UINT fps, EncoderStage& stage) {
        stage = EncoderStage::Activation;
        TRY(activation->ActivateObject(IID_PPV_ARGS(&transform.codec)));
        ComPtr<IMFAttributes> attributes;
        stage = EncoderStage::Unlock;
        TRY(transform.codec->GetAttributes(&attributes));
        // Strict asynchronous MFTs also reject GetStreamIDs until the caller opts in.
        TRY(attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        stage = EncoderStage::Streams;
        TRY(transform.FindStreamIds());
        stage = EncoderStage::DeviceManager;
        TRY(transform.codec->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,
            reinterpret_cast<ULONG_PTR>(gpu.manager.Get())));
        // The Android AVC viewer accepts Main. CABAC reduces the cost of
        // independent refresh pictures without adding reordered pictures.
        const bool internetAvc = internet && !main420;
        ComPtr<ICodecAPI> settings;
        if (SUCCEEDED(transform.codec->QueryInterface(IID_ICodecAPI, reinterpret_cast<void**>(settings.GetAddressOf())))) {
            TryCodecSetting(settings.Get(), CODECAPI_AVLowLatencyMode, TRUE, true);
            TryCodecSetting(settings.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
            if (internetAvc) TryCodecSetting(settings.Get(), CODECAPI_AVEncH264CABACEnable, TRUE, true);
            // The Internet stream is reliable and starts with a new encoder
            // on every connection. Avoid a large refresh burst every second.
            TryCodecSetting(settings.Get(), CODECAPI_AVEncMPVGOPSize, internet ? fps * 15 : fps);
            if (internet) {
                TryCodecSetting(settings.Get(), CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR);
                TryCodecSetting(settings.Get(), CODECAPI_AVEncCommonMeanBitRate, MFGetAttributeUINT32(out, MF_MT_AVG_BITRATE, 0));
                // Spread AVC refresh across pictures instead of periodically
                // sending the entire desktop in one large UDP burst. Drivers
                // without this option retain the 15-second GOP above.
                if (!main420)
                    TryCodecSetting(settings.Get(), CODECAPI_AVEncVideoGradualIntraRefresh, 1);
                // Bound Internet keyframe bursts for both AVC and HEVC Main.
                // Some drivers only accept this before committing the output type.
                const UINT rate = MFGetAttributeUINT32(out, MF_MT_AVG_BITRATE, 0);
                // The 1080p HEVC encoder keeps its opening buffer across rate
                // changes. Limit bursts when motion resumes at a lower rate.
                const bool lowRateHevc = main420 && fps >= 50 && rate <= 3000000 &&
                    width <= 1920 && height <= 1080;
                const UINT bytes = width <= 1280 && height <= 720 ? 16000u : lowRateHevc ? 12500u : 32000u;
                TryCodecSetting(settings.Get(), CODECAPI_AVEncCommonBufferSize, std::max(bytes, rate / (4 * fps)));
            }
        }
        stage = EncoderStage::OutputFormat;
        if (internetAvc) TRY(out->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main));
        HRESULT outputResult = transform.codec->SetOutputType(transform.outputId, out, 0);
        if (FAILED(outputResult) && internetAvc) {
            // Keep the original format on hardware that rejects Main.
            if (settings) TryCodecSetting(settings.Get(), CODECAPI_AVEncH264CABACEnable, FALSE, true);
            TRY(out->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
            outputResult = transform.codec->SetOutputType(transform.outputId, out, 0);
        }
        TRY(outputResult);
        stage = EncoderStage::InputFormat;
        TRY(transform.codec->SetInputType(transform.inputId, in, 0));
        stage = EncoderStage::Start;
        TRY(transform.codec.As(&events));
        return transform.Start();
    }

    // Keep a short heartbeat for the phone's display and input freshness
    // checks. Only suppress raw captures, never encoded reference pictures.
    bool SkipInternetRepeat(ID3D11Texture2D* surface = nullptr) {
        if (!internet || !haveDesktop) return false;
        const auto now = std::chrono::steady_clock::now();
        if (now - lastGraphicsInput >= std::chrono::milliseconds(180)) return false;
        if (surface) {
            // Probe behind the previous encode. During motion, avoid a
            // synchronous GPU readback for every frame. A hint never lets
            // us skip without confirming the current pair pixel for pixel.
            if (probePending) {
                settling = ComparisonEqual();
                probePending = false;
            }
            if (!settling) {
                if (now >= nextProbe) {
                    probePending = CompareDesktop(surface);
                    nextProbe = now + std::chrono::milliseconds(75);
                }
                return false;
            }
            if (!MatchesDesktop(surface)) {
                settling = false;
                return false;
            }
        }
        skippedIdle = true;
        return true;
    }

    HRESULT ReuseDesktop() {
        if (trace) ++trace->captureTimeouts;
        if (SkipInternetRepeat()) return S_FALSE;
        return haveDesktop ? S_OK : S_FALSE;
    }

    void CopyDesktop(ID3D11Texture2D* source, TraceInput* row) {
        auto* timer = row ? trace->StartGpu(row->gpuCopyUs) : nullptr;
        if (row) row->copy = EncoderTrace::Now();
        gpu.context->CopyResource(desktop.Get(), source);
        if (row) row->copied = EncoderTrace::Now();
        if (timer) trace->EndGpu(timer);
        haveDesktop = true;
    }

    // A small sample guides input timing. It cannot authorize skipping a frame.
    static constexpr UINT SampleRows = DesktopScroll::Capture::ProbeRows;
    void SampleReturn(ID3D11Texture2D* previous, ID3D11Texture2D* surface) {
        if (!returnRows && FAILED(gpu.Texture(desktopWidth, 2 * SampleRows,
            DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_STAGING, 0, returnRows))) return;
        for (UINT i = 0; i < SampleRows; ++i) {
            const UINT y = desktopHeight * (2 * i + 1) / (2 * SampleRows);
            const D3D11_BOX line{0, y, 0, desktopWidth, y + 1, 1};
            gpu.context->CopySubresourceRegion(returnRows.Get(), 0, 0, 2*i, 0, previous, 0, &line);
            gpu.context->CopySubresourceRegion(returnRows.Get(), 0, 0, 2*i+1, 0, surface, 0, &line);
        }
        rowsPending = true;
    }

    bool RepeatedOnReturn() {
        if (!rowsPending) return false;
        D3D11_MAPPED_SUBRESOURCE data{};
        // This is only a phase hint. Never stall the encoder or drop a frame.
        const HRESULT hr = gpu.context->Map(returnRows.Get(), 0, D3D11_MAP_READ,
            D3D11_MAP_FLAG_DO_NOT_WAIT, &data);
        // Retry a busy mapping on a later capture notification.
        rowsPending = hr == DXGI_ERROR_WAS_STILL_DRAWING;
        if (FAILED(hr)) return false;
        const auto* line = static_cast<const BYTE*>(data.pData);
        bool same = true;
        if (scroll && scroll->movie) {
            same = scroll->SameRegion(line, data.RowPitch);
        } else {
            for (UINT i = 0; i < SampleRows && same; ++i, line += data.RowPitch * 2)
                same = std::memcmp(line, line + data.RowPitch, desktopWidth * 4) == 0;
        }
        gpu.context->Unmap(returnRows.Get(), 0);
        return same;
    }

    // Some indirect displays keep delivering WGC frames on a stationary
    // desktop. Compare all active pixels before discarding any such frame.
    // This also covers a short settling interval before a display receipt.
    ComPtr<ID3D11ComputeShader> compareDesktop;
    ComPtr<ID3D11ShaderResourceView> desktopView;
    ComPtr<ID3D11Buffer> difference, readback;
    ComPtr<ID3D11UnorderedAccessView> different;
    HRESULT PrepareComparison() {
        auto* dev = gpu.d3d.Get();
        TRY(dev->CreateShaderResourceView(desktop.Get(), nullptr, &desktopView));
        D3D11_BUFFER_DESC buffer{};
        buffer.ByteWidth = sizeof(UINT);
        buffer.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        TRY(dev->CreateBuffer(&buffer, nullptr, &difference));
        D3D11_UNORDERED_ACCESS_VIEW_DESC u{};
        u.Format = DXGI_FORMAT_R32_UINT;
        u.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        u.Buffer.NumElements = 1;
        TRY(dev->CreateUnorderedAccessView(difference.Get(), &u, &different));
        buffer.Usage = D3D11_USAGE_STAGING;
        buffer.BindFlags = 0;
        buffer.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        TRY(dev->CreateBuffer(&buffer, nullptr, &readback));
        return dev->CreateComputeShader(CompareDesktopCS, sizeof(CompareDesktopCS), nullptr, &compareDesktop);
    }

    bool CompareDesktop(ID3D11Texture2D* surface) {
        if (!compareDesktop && FAILED(PrepareComparison())) return false;
        ComPtr<ID3D11ShaderResourceView> candidate;
        if (FAILED(gpu.d3d->CreateShaderResourceView(surface, nullptr, &candidate))) return false;
        auto* ctx = gpu.context.Get();
        const UINT zeros[4]{};
        ctx->ClearUnorderedAccessViewUint(different.Get(), zeros);
        ID3D11ShaderResourceView* inputs[]{candidate.Get(), desktopView.Get()};
        ctx->CSSetShader(compareDesktop.Get(), nullptr, 0);
        ctx->CSSetShaderResources(0, 2, inputs);
        ctx->CSSetUnorderedAccessViews(0, 1, different.GetAddressOf(), nullptr);
        ctx->Dispatch((desktopWidth + 15) / 16, (desktopHeight + 15) / 16, 1);
        ID3D11UnorderedAccessView* none = nullptr;
        ctx->CSSetUnorderedAccessViews(0, 1, &none, nullptr);
        ID3D11ShaderResourceView* empty[2]{};
        ctx->CSSetShaderResources(0, 2, empty);
        ctx->CSSetShader(nullptr, nullptr, 0);
        ctx->CopyResource(readback.Get(), difference.Get());
        return true;
    }

    bool ComparisonEqual() {
        auto* ctx = gpu.context.Get();
        D3D11_MAPPED_SUBRESOURCE data{};
        if (FAILED(ctx->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &data))) return false;
        const bool same = !*static_cast<const UINT*>(data.pData);
        ctx->Unmap(readback.Get(), 0);
        if (internet && graphicsCapture) {
            ++sourceCounts.samples;
            if (!same) ++sourceCounts.changes;
        }
        return same;
    }

    bool MatchesDesktop(ID3D11Texture2D* surface) {
        probePending = false;
        return CompareDesktop(surface) && ComparisonEqual();
    }

    // Keep D3D operations on the capture thread. The caller owns the snapshot.
    UINT CopyStillPixels(BYTE* pixels, UINT capacity) {
        if (!graphicsCapture || !haveDesktop || width != desktopWidth || height != desktopHeight
            || width * height * 4 > capacity || !pixels) return 0;
        if (!stillPixels && FAILED(gpu.Texture(width, height, DXGI_FORMAT_B8G8R8A8_UNORM,
            D3D11_USAGE_STAGING, 0, stillPixels))) return 0;
        auto* ctx = gpu.context.Get();
        ctx->CopyResource(stillPixels.Get(), desktop.Get());
        D3D11_MAPPED_SUBRESOURCE data{};
        if (FAILED(ctx->Map(stillPixels.Get(), 0, D3D11_MAP_READ, 0, &data))) return 0;
        const auto* src = static_cast<const BYTE*>(data.pData);
        const UINT stride = width * 4;
        for (UINT y = 0; y < height; ++y)
            std::memcpy(pixels + y * stride, src + y * data.RowPitch, stride);
        ctx->Unmap(stillPixels.Get(), 0);
        return stride * height;
    }

    HRESULT CaptureWindowsFrame(TraceInput* row) try {
        WindowsCapture::Frame frame{nullptr};
        UINT arrivals = 0;
        WindowsCapture::Frame previous{nullptr};
        bool advanced = false, checkRepeat = false, comparePrior = false;
        const HRESULT result = graphicsCapture->Take(frame, arrivals, previous, advanced, checkRepeat, comparePrior,
            row ? &row->wgcId : nullptr);
        if (row) row->acquired = EncoderTrace::Now();
        if (result == S_FALSE) {
            if (internet) ++sourceCounts.empty;
            if (trace) ++trace->captureTimeouts;
            if (!haveDesktop || SkipInternetRepeat() || (sparseVideo && std::chrono::steady_clock::now() - lastGraphicsInput < IdleRefresh()))
                return S_FALSE;
            if (idleFrames < 2) ++idleFrames;
            return S_OK;
        }
        TRY(result);
        rowsPending = false;
        idleFrames = 0;
        const auto size = frame.ContentSize();
        if (size.Width != static_cast<INT>(desktopWidth) || size.Height != static_cast<INT>(desktopHeight))
            return DXGI_ERROR_ACCESS_LOST;
        auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        ComPtr<ID3D11Texture2D> surface;
        TRY(access->GetInterface(IID_PPV_ARGS(&surface)));
        if (row) {
            row->kind = 'W';
            row->accumulated = arrivals;
        }
        if (internet) {
            sourceCounts.arrivals += arrivals;
            ++sourceCounts.taken;
            if (SkipInternetRepeat(surface.Get())) {
                ++sourceCounts.repeats;
                return S_FALSE;
            }
            CopyDesktop(surface.Get(), row);
            return S_OK;
        }
        // Games can keep presenting identical pixels indefinitely. A possible
        // repeat has to pass a complete comparison. Let a picture through
        // after 75 ms for the viewer's normal idle confirmation.
        const auto now = std::chrono::steady_clock::now();
        const bool comparable = sparseVideo && haveDesktop && !graphicsInputsInFlight && !previous;
        const bool eligible = comparable && !advanced;
        const bool check = settling || (probePending && ComparisonEqual());
        probePending = settling = false;
        const bool compare = comparable && (checkRepeat || (eligible && check))
            && now - lastGraphicsInput < std::chrono::milliseconds(75);
        const bool same = compare && MatchesDesktop(surface.Get());
        if (same) {
            if (checkRepeat && graphicsCapture->RetryRepeat()) return S_FALSE;
            if (check && eligible) {
                settling = true;
                return S_FALSE;
            }
        }
        // WGC includes the pointer unless the controlling viewer draws it locally.
        if (advanced && haveDesktop) {
            SampleReturn(desktop.Get(), surface.Get());
        } else if (previous && previous != frame && previous.ContentSize() == size) {
            auto prior = previous.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            ComPtr<ID3D11Texture2D> earlier;
            if (SUCCEEDED(prior->GetInterface(IID_PPV_ARGS(&earlier)))) {
                if (comparePrior && haveDesktop) SampleReturn(desktop.Get(), earlier.Get());
                else if (!comparePrior) SampleReturn(earlier.Get(), surface.Get());
            }
        } else if (eligible && now >= nextProbe) {
            // Overlap the probe with encoding. It is only a hint about
            // the previous pair. Recheck the actual next picture above.
            if (compare) settling = same;
            else probePending = CompareDesktop(surface.Get());
            nextProbe = now + std::chrono::milliseconds(200);
        }
        CopyDesktop(surface.Get(), row);
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }

    HRESULT Capture(TraceInput* row) {
        if (trace) ++trace->captureCalls;
        if (row) row->acquire = EncoderTrace::Now();
        if (graphicsCapture) return CaptureWindowsFrame(row);
        DXGI_OUTDUPL_FRAME_INFO info{};
        ComPtr<IDXGIResource> resource;
        HRESULT result = duplication->AcquireNextFrame(0, &info, &resource);
        if (row) row->acquired = EncoderTrace::Now();
        if (result == DXGI_ERROR_WAIT_TIMEOUT) return ReuseDesktop();
        TRY(result);
        if (row) {
            row->present = info.LastPresentTime.QuadPart;
            row->kind = row->present ? 'D' : 'P';
            row->accumulated = info.AccumulatedFrames;
        }
        if (info.LastMouseUpdateTime.QuadPart != 0)
            separatePointer = info.PointerPosition.Visible != FALSE;
        ComPtr<ID3D11Texture2D> frame;
        result = resource.As(&frame);
        if (SUCCEEDED(result)) {
            if (SkipInternetRepeat(frame.Get())) result = S_FALSE;
            else CopyDesktop(frame.Get(), row);
        }
        duplication->ReleaseFrame();
        return result;
    }

    HRESULT PrepareScroll(BYTE* data, UINT* length) {
        // Let rate control settle before keeping a long-lived reference.
        // A pending HEVC picture always goes first.
        if (!hevc || !graphicsCapture || !haveDesktop || graphicsInputsInFlight || mixed ||
            width != desktopWidth || height != desktopHeight || nextTime < nextScroll || scrollUnavailable)
            return S_FALSE;
        if (!scroll) {
            scroll.reset(new (std::nothrow) DesktopScroll::Capture{});
            if (!scroll || FAILED(scroll->Create(gpu, desktop.Get(), width, height))) {
                scroll.reset();
                scrollUnavailable = true;
                return S_FALSE;
            }
        }
        gpu.context->CopyResource(scroll->previous.Get(), desktop.Get());
        const HRESULT hr = Capture(nullptr);
        if (hr != S_OK) return hr;
        preparedDesktop = true;
        *length = scroll->Read(gpu, data, false, trackScrollVideo);
        return *length ? S_OK : S_FALSE;
    }

    HRESULT Submit() {
        auto* row = trace ? trace->Input(nextTime) : nullptr;
        // Consume the latest staged Internet surface or a rejected scroll
        // without acquiring a second frame.
        const bool prepared = std::exchange(preparedDesktop, false);
        const auto start = hevc ? Clock::time_point{} : Clock::now();
        const HRESULT captured = prepared ? S_OK : Capture(row);
        if (captured != S_OK) return captured;
        if (hevc) {
            // Give the encoder a short run after a scene cut. This avoids
            // retaining the first coarse video frame as a scroll reference
            // and limits the cost of probing continuously changing video.
            if (prepared) nextScroll = nextTime + 12;
            if (scroll) scroll->RestartRefresh();
            ID3D11Texture2D* owned = nullptr;
            if (row) row->alloc = EncoderTrace::Now();
            TRY(live.api->acquire(hevc, &owned));
            if (row) row->allocated = EncoderTrace::Now();
            if (width == desktopWidth && height == desktopHeight)
                gpu.context->CopyResource(owned, desktop.Get());
            else
                TRY(convert.Blit(desktop.Get(), 0, owned, trace.get(), row));
            if (row) row->submit = EncoderTrace::Now();
            TRY(live.api->submit(hevc, nextTime));
            if (mixed) mixed->Stage(gpu, desktop.Get(), nextTime);
            if (graphicsCapture) {
                lastGraphicsInput = std::chrono::steady_clock::now();
                ++graphicsInputsInFlight;
            }
            if (row) { row->submitted = EncoderTrace::Now(); trace->CommitInput(); }
            nextTime += duration;
            return S_OK;
        }
        stamps[(nextTime / duration) % 16] = {nextTime, start, Clock::now()};
        ComPtr<ID3D11Texture2D> texture;
        if (row) row->alloc = EncoderTrace::Now();
        TRY(gpu.Texture(width, height, DXGI_FORMAT_NV12, D3D11_USAGE_DEFAULT, D3D11_BIND_RENDER_TARGET, texture));
        if (row) row->allocated = EncoderTrace::Now();
        const bool filtered = refreshTime == nextTime && targetBitrate <= 5000000 && refreshPixels &&
            SUCCEEDED(reduceRefresh.Blit(desktop.Get(), 0, refreshPixels.Get())) &&
            SUCCEEDED(expandRefresh.Blit(refreshPixels.Get(), 0, texture.Get(), trace.get(), row));
        if (!filtered) TRY(convert.Blit(desktop.Get(), 0, texture.Get(), trace.get(), row));
        ComPtr<IMFMediaBuffer> buffer;
        TRY(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), texture.Get(), 0, FALSE, &buffer));
        TRY(buffer->SetCurrentLength(width * height * 3 / 2));
        ComPtr<IMFSample> sample;
        TRY(MFCreateSample(&sample));
        TRY(sample->AddBuffer(buffer.Get()));
        TRY(sample->SetSampleTime(nextTime));
        TRY(sample->SetSampleDuration(duration));
        if (row) row->submit = EncoderTrace::Now();
        TRY(transform.codec->ProcessInput(transform.inputId, sample.Get(), 0));
        // A late WGC callback or paced write should not shift every later
        // slot. Recover up to a third of a slot on the next fresh surface,
        // and discard any credit after a missed refresh or idle period.
        if (main420 && graphicsCapture && internet) {
            const auto period = std::chrono::nanoseconds(duration * 100);
            // Carry the original deadline forward on an early submission.
            // Otherwise a run of early wakes could exceed the requested cap.
            if (start + scrollLead < nextScrollSlot || start - nextScrollSlot >= period)
                nextScrollSlot = start;
            else
                nextScrollSlot = std::max(nextScrollSlot, start - period / 3);
            nextScrollSlot += period;
        }
        if (graphicsCapture || internet)
            lastGraphicsInput = std::chrono::steady_clock::now();
        if (graphicsCapture) ++graphicsInputsInFlight;
        if (row) {
            row->submitted = EncoderTrace::Now();
            trace->CommitInput();
        }
        nextTime += duration;
        --requests;
        return S_OK;
    }

    void AddParameterSets(BYTE* data, UINT capacity, UINT* length) {
        // Several hardware MFTs supply the parameter sets separately.
        for (UINT index = 2; index + 1 < std::min(*length, 256U); ++index) {
            if (data[index - 2] == 0 && data[index - 1] == 0 && data[index] == 1
                && (main420 ? ((data[index + 1] >> 1) & 0x3f) == 32 : (data[index + 1] & 0x1f) == 7)) return;
        }
        ComPtr<IMFMediaType> type;
        UINT32 size = 0;
        if (FAILED(transform.codec->GetOutputCurrentType(transform.outputId, &type))
            || FAILED(type->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER, &size))
            || size < 4 || size > 4096 || size > capacity - *length) return;
        BYTE prefix[4096];
        if (FAILED(type->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER, prefix, size, nullptr))
            || prefix[0] != 0 || prefix[1] != 0 || (prefix[2] != 1 && (prefix[2] != 0 || prefix[3] != 1))) return;
        std::memmove(data + size, data, *length);
        std::memcpy(data, prefix, size);
        *length += size;
    }

    HRESULT ReceiveHevc(BYTE* destination, UINT capacity, UINT* written, TracePacket*& packet) {
        int bytes = 0;
        int64_t pts = 0;
        const auto start = EncoderTrace::Now();
        TRY(live.api->receive(hevc, destination, capacity, &bytes, &pts));
        *written = static_cast<UINT>(bytes);
        if (!bytes) {
            if (trace) trace->lastEmpty = EncoderTrace::Now();
            return S_FALSE;
        }
        if (graphicsInputsInFlight) --graphicsInputsInFlight;
        if (mixed) mixed->packet = pts;
        packet = trace ? trace->Packet() : nullptr;
        if (packet) {
            packet->pts = pts; packet->lastEmpty = trace->lastEmpty;
            packet->pull = start; packet->copied = EncoderTrace::Now(); packet->bytes = bytes;
        }
        return S_OK;
    }

    HRESULT ReadEncoderEvents() {
        for (int i = 0; i < 32; ++i) {
            ComPtr<IMFMediaEvent> event;
            HRESULT result = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event);
            if (result == MF_E_NO_EVENTS_AVAILABLE) break;
            TRY(result);
            MediaEventType type;
            HRESULT status = S_OK;
            TRY(event->GetType(&type));
            TRY(event->GetStatus(&status));
            TRY(status);
            if (type == METransformNeedInput) {
                ++requests;
                if (trace) ++trace->needInput;
            }
            if (type == METransformHaveOutput) {
                ++outputs;
                if (trace) ++trace->haveOutput;
            }
        }
        return S_OK;
    }

    HRESULT Poll(BYTE* destination, UINT capacity, UINT* written, bool& submitted) {
        if (trace) ++trace->polls;
        *written = 0;
        if (hevc) {
            TracePacket* packet = nullptr;
            HRESULT received = ReceiveHevc(destination, capacity, written, packet);
            TRY(received);
            if (!submitted && graphicsInputsInFlight < 2) {
                const HRESULT hr = Submit();
                TRY(hr);
                submitted = hr == S_OK;
                // Sending a frame can make a packet ready synchronously. Check once
                // before returning to the caller's timed wait.
                if (received == S_FALSE && submitted)
                    received = ReceiveHevc(destination, capacity, written, packet);
            }
            if (packet) packet->returned = EncoderTrace::Now();
            return received;
        }
        TRY(ReadEncoderEvents());
        TracePacket* packet = nullptr;
        if (outputs) {
            packet = trace ? trace->Packet() : nullptr;
            if (packet) {
                packet->lastEmpty = trace->lastEmpty;
                packet->pull = EncoderTrace::Now();
            }
            ComPtr<IMFSample> sample;
            TRY(transform.Output(sample));
            --outputs;
            if (!sample) return E_UNEXPECTED;
            LONGLONG pts = -1;
            frameTiming = 0;
            if (SUCCEEDED(sample->GetSampleTime(&pts)) && pts >= 0) {
                if (packet) packet->pts = pts;
                const auto& stamp = stamps[(pts / duration) % 16];
                if (stamp.pts == pts)
                    frameTiming = (Tenths(stamp.captured - stamp.start) << 16) |
                        Tenths(Clock::now() - stamp.captured);
            }
            TRY(CopySample(sample.Get(), destination, capacity, written));
            if (graphicsInputsInFlight) --graphicsInputsInFlight;
            // A transform may already have older outputs in flight. Only
            // supply configuration to the requested random-access picture.
            bool refresh = refreshTime >= 0 && pts >= refreshTime;
            if (refresh) refreshTime = -1;
            if (!sentFirst || (refresh && MFGetAttributeUINT32(sample.Get(), MFSampleExtension_CleanPoint, 0))) {
                sentFirst = true;
                AddParameterSets(destination, capacity, written);
            }
            if (packet) {
                packet->copied = EncoderTrace::Now();
                packet->bytes = *written;
            }
        } else if (trace) {
            trace->lastEmpty = EncoderTrace::Now();
        }
        // Feed the next available input even when retrieving a frame produced on a previous tick.
        if (requests && !submitted) {
            const HRESULT result = Submit();
            TRY(result);
            submitted = result == S_OK;
        }
        if (packet) packet->returned = EncoderTrace::Now();
        return *written ? S_OK : S_FALSE;
    }

    void WaitForEncoder(DWORD microseconds) {
        if (!pollTimerTried) {
            constexpr DWORD highResolution = 0x00000002;
            pollTimerTried = true;
            pollTimer.reset(CreateWaitableTimerExW(nullptr, nullptr, highResolution, TIMER_MODIFY_STATE | SYNCHRONIZE));
        }
        if (pollTimer) {
            LARGE_INTEGER due{};
            due.QuadPart = -static_cast<LONGLONG>(microseconds) * 10;
            if (SetWaitableTimer(pollTimer.get(), &due, 0, nullptr, nullptr, FALSE)) {
                WaitForSingleObject(pollTimer.get(), 2);
                return;
            }
        }
        Sleep(1);
    }
};

#include "PreviewPresent.inc"

// The Windows H.264 MFT can hold a complete picture until the next sample
// when an encoder appends a filler_data NAL. Keep the received access unit
// intact and omit its trailing padding only from the decoder's input view.
static UINT DecoderPictureLength(const BYTE* data, UINT length) {
    while (length >= 6) {
        UINT end = length;
        while (end && data[end - 1] == 0) --end;
        if (!end || data[--end] != 0x80) break;
        while (end && data[end - 1] == 0xff) --end;
        if (end < 5 || data[end - 1] != 0x0c || data[end - 2] != 1 ||
            data[end - 3] != 0 || data[end - 4] != 0) break;

        UINT start = end - 4;
        if (start && data[start - 1] == 0) --start;
        UINT first = 0;
        while (first < start && data[first] == 0) ++first;
        if (first < 2 || first + 1 >= start || data[first] != 1) break;
        length = start;
    }
    return length;
}

struct Decoder {
    AjiLiveModule live;
    aji_live_decoder* hevc{};
    ~Decoder() { if (hevc) live.api->destroy_decoder(hevc); }
    MediaFoundation media;
    Device gpu;
    Converter convert;
    Transform transform;
    ComPtr<ID3D11Texture2D> bgra, staging;
    Chroma420 bitmapChroma;
    DXGI_FORMAT bitmapFormat = DXGI_FORMAT_UNKNOWN;
    GpuPresenter presenter;
    std::unique_ptr<MixedText::Display> mixed;
    std::unique_ptr<DesktopScroll::Display> scroll;
    ID3D11Texture2D* scrollBase = nullptr; // Borrowed until the next libaji decode.
    UINT baseSlice{}, baseWidth{}, baseHeight{}, baseCoded{};
    bool delayedHevc = false;
    bool latestH264 = false;
    PresentationTimeout presentationTimeout;
    HRESULT presentationError = S_OK;
    bool lowDelayDecode = false;
    UINT width = 0, height = 0, codedHeight = 0;
    LONGLONG time = 0, frameDuration = 10000000LL / 30;
    UINT fps = 30;

    HRESULT Init(bool useHevc = false) {
        TRY(media.result);
        TRY(gpu.Create());
        if (useHevc) {
            // Require the standard HEVC Main 4:4:4 profile and native 8-bit output.
            static const GUID main444 = {0x4008018f,0xf537,0x4b36,{0x98,0xcf,0x61,0xaf,0x8a,0x2c,0x1a,0x33}};
            ComPtr<ID3D11VideoDevice> video;
            TRY(gpu.d3d.As(&video));
            BOOL supported = FALSE;
            TRY(video->CheckVideoDecoderFormat(&main444, DXGI_FORMAT_AYUV, &supported));
            if (!supported) return DXGI_ERROR_UNSUPPORTED;
            TRY(live.Open());
            TRY(live.api->create_decoder(gpu.d3d.Get(), MaxHevcWidth, MaxHevcHeight, &hevc));
            fps = 60; lowDelayDecode = true;
            return S_OK;
        }
        // The in-box decoder uses DXVA when the D3D11 manager and output surfaces are accepted.
        TRY(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&transform.codec)));
        TRY(transform.FindStreamIds());
        ComPtr<ICodecAPI> settings;
        // The in-box H.264 decoder accepts VT_UI4 for this property.
        if (SUCCEEDED(transform.codec->QueryInterface(IID_ICodecAPI, reinterpret_cast<void**>(settings.GetAddressOf()))))
            lowDelayDecode = TryCodecSetting(settings.Get(), CODECAPI_AVLowLatencyMode, 1) == S_OK;
        TRY(transform.codec->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(gpu.manager.Get())));
        ComPtr<IMFMediaType> input;
        TRY(MFCreateMediaType(&input));
        TRY(input->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        TRY(input->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
        TRY(transform.codec->SetInputType(transform.inputId, input.Get(), 0));
        TRY(ConfigureOutput());
        return transform.Start();
    }

    HRESULT ConfigureOutput() {
        for (DWORD index = 0; ; ++index) {
            ComPtr<IMFMediaType> type;
            HRESULT result = transform.codec->GetOutputAvailableType(transform.outputId, index, &type);
            if (result == MF_E_NO_MORE_TYPES) return MF_E_INVALIDMEDIATYPE;
            TRY(result);
            GUID subtype{};
            if (SUCCEEDED(type->GetGUID(MF_MT_SUBTYPE, &subtype)) && subtype == MFVideoFormat_NV12) {
                UINT w = 0, h = 0;
                if (SUCCEEDED(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h))
                    && (w > MaxWidth || h > MaxHeight + 8))
                    return MF_E_INVALIDMEDIATYPE;
                TRY(transform.codec->SetOutputType(transform.outputId, type.Get(), 0));
                UINT numerator = 0, denominator = 0;
                if (SUCCEEDED(MFGetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, &numerator, &denominator))
                    && denominator && numerator >= denominator && UINT64(numerator) <= UINT64(denominator) * MaxFps) {
                    fps = static_cast<UINT>((UINT64(numerator) + denominator / 2) / denominator);
                    frameDuration = 10000000LL * denominator / numerator;
                }
                width = height = codedHeight = 0;
                return S_OK;
            }
        }
    }

    HRESULT ReadSample(IMFSample* sample, BYTE* destination, UINT capacity, PreviewSample& output,
        const PreviewTarget* target) {
        // Draining a backed-up MFT can display a previous input. Its pixels
        // must never authorize an idle receipt for the newest packet.
        LONGLONG stamp;
        latestH264 = SUCCEEDED(sample->GetSampleTime(&stamp)) && stamp == time;
        ComPtr<IMFMediaType> type;
        TRY(transform.codec->GetOutputCurrentType(transform.outputId, &type));
        UINT w = 0, h = 0;
        TRY(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h));
        if (!w || !h || w > MaxWidth || h > MaxHeight + 8) return MF_E_INVALIDMEDIATYPE;
        // H.264 may report a macroblock-aligned size (for example 640x368
        // for a 640x360 desktop). Use the same visible area for both previews.
        UINT visibleHeight = std::min(h, MaxHeight);
        MFVideoArea area{};
        UINT32 bytes = 0;
        auto aperture = [&](REFGUID key) {
            return SUCCEEDED(type->GetBlob(key, reinterpret_cast<BYTE*>(&area), sizeof(area), &bytes))
                && bytes == sizeof(area);
        };
        if (aperture(MF_MT_MINIMUM_DISPLAY_APERTURE) || aperture(MF_MT_GEOMETRIC_APERTURE)) {
            if (area.OffsetX.value || area.OffsetY.value || area.OffsetX.fract || area.OffsetY.fract ||
                area.Area.cx <= 0 || area.Area.cy <= 0 || UINT(area.Area.cx) > w || UINT(area.Area.cy) > visibleHeight)
                return MF_E_INVALIDMEDIATYPE;
            w = UINT(area.Area.cx);
            visibleHeight = UINT(area.Area.cy);
        }
        ComPtr<IMFMediaBuffer> sampleBuffer;
        TRY(sample->GetBufferByIndex(0, &sampleBuffer));
        ComPtr<IMFDXGIBuffer> dxgi;
        TRY(sampleBuffer.As(&dxgi));
        ComPtr<ID3D11Texture2D> surface;
        TRY(dxgi->GetResource(IID_PPV_ARGS(&surface)));
        UINT slice = 0;
        TRY(dxgi->GetSubresourceIndex(&slice));
        return ReadSurface(surface.Get(), slice, w, h, visibleHeight, DXGI_FORMAT_NV12, destination, capacity, output, target);
    }

    HRESULT ReadSurface(ID3D11Texture2D* surface, UINT slice, UINT w, UINT h, UINT visibleHeight, DXGI_FORMAT format,
                        BYTE* destination, UINT capacity, PreviewSample& output, const PreviewTarget* target) {

        if (target && SUCCEEDED(presentationError)) {
            const auto started = std::chrono::steady_clock::now();
            const HRESULT result = presenter.Present(gpu, surface, slice, w, h, visibleHeight, fps, format, *target, mixed.get());
            bool stalled = presentationTimeout.Observe(std::chrono::steady_clock::now(), result == S_FALSE);
            if (stalled && presenter.DisableLowLatency()) {
                presentationTimeout = {};
                stalled = false; // Give standard direct preview its own recovery window.
            }
            if (SUCCEEDED(result) && !stalled) {
                output.width = w;
                output.height = visibleHeight;
                output.mode = result == S_OK ? (presenter.LowLatencyActive() ? 4 : 2) : 3;
                if (result == S_OK)
                    output.submitMilliseconds = std::chrono::duration<double, std::milli>(
                        std::chrono::steady_clock::now() - started).count();
                return S_OK;
            }
            presentationError = stalled ? DXGI_ERROR_WAIT_TIMEOUT : result;
            presenter = GpuPresenter{};
        }

        if (w != width || h != codedHeight || visibleHeight != height || bitmapFormat != format) {
            bitmapFormat = format;
            width = w;
            codedHeight = h;
            height = visibleHeight;
            TRY(gpu.Texture(width, height, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_STAGING, 0, staging));
            bitmapChroma = {};
            // Use the same native-size text reconstruction as the direct presenter.
            if (format != DXGI_FORMAT_NV12 || width % 2 || height % 2 ||
                FAILED(bitmapChroma.Create(gpu, width, height, bgra))) {
                bitmapChroma = {};
                TRY(gpu.Texture(width, height, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT, D3D11_BIND_RENDER_TARGET, bgra));
                if (format != DXGI_FORMAT_B8G8R8A8_UNORM) {
                    TRY(convert.Create(gpu, width, codedHeight, width, height, fps,
                        format, DXGI_FORMAT_B8G8R8A8_UNORM));
                    const RECT visible{0,0,LONG(w),LONG(visibleHeight)};
                    convert.context->VideoProcessorSetStreamSourceRect(convert.processor.Get(), 0, TRUE, &visible);
                }
            }
        }
        if (format == DXGI_FORMAT_B8G8R8A8_UNORM) gpu.context->CopyResource(bgra.Get(), surface);
        else if (bitmapChroma.target) bitmapChroma.Draw(gpu, surface, slice, width, height);
        else TRY(convert.Blit(surface, slice, bgra.Get()));
        // Bitmap preview reads the converted picture back before the UI draws its cursor.
        if (mixed && mixed->grid.Fits(width, height))
            mixed->Draw(gpu, bgra.Get());
        gpu.context->CopyResource(staging.Get(), bgra.Get());
        const UINT stride = width * 4;
        if (!destination || stride * height > capacity) return MF_E_BUFFERTOOSMALL;
        D3D11_MAPPED_SUBRESOURCE mapped{};
        TRY(gpu.context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        if (mapped.RowPitch == stride)
            std::memcpy(destination, mapped.pData, stride * height);
        else
            for (UINT row = 0; row < height; ++row)
                std::memcpy(destination + row * stride,
                    static_cast<const BYTE*>(mapped.pData) + row * mapped.RowPitch, stride);
        gpu.context->Unmap(staging.Get(), 0);
        output.width = width;
        output.height = height;
        output.mode = 1;
        output.presentationError = presentationError;
        return S_OK;
    }

    HRESULT ReplayScroll(const BYTE* data, UINT length, BYTE* pixels, UINT capacity,
        PreviewSample& sample, const PreviewTarget* target) {
        sample = {};
        if (!hevc || delayedHevc || (!scrollBase && !scroll)) return E_INVALIDARG;
        if (!scroll) {
            scroll.reset(new (std::nothrow) DesktopScroll::Display{});
            if (!scroll) return E_OUTOFMEMORY;
            TRY(scroll->Create(gpu, baseWidth, baseHeight, baseCoded));
        }
        TRY(scroll->Apply(gpu, scrollBase, baseSlice, data, length));
        scrollBase = nullptr;
        return ReadSurface(scroll->image[scroll->active].Get(), 0, baseWidth, baseHeight, baseHeight,
            DXGI_FORMAT_B8G8R8A8_UNORM, pixels, capacity, sample, target);
    }

    HRESULT Drain(BYTE* destination, UINT capacity, PreviewSample& sample, const PreviewTarget* target) {
        for (int i = 0; i < 4; ++i) {
            ComPtr<IMFSample> output;
            HRESULT result = transform.Output(output);
            if (result == MF_E_TRANSFORM_STREAM_CHANGE) {
                TRY(ConfigureOutput());
                continue;
            }
            if (result == MF_E_TRANSFORM_NEED_MORE_INPUT || result == MF_E_NOTACCEPTING) return S_FALSE;
            TRY(result);
            return output ? ReadSample(output.Get(), destination, capacity, sample, target) : E_UNEXPECTED;
        }
        return MF_E_INVALIDMEDIATYPE;
    }

    HRESULT Decode(const BYTE* encoded, UINT length, BYTE* destination, UINT capacity,
        PreviewSample& sample, const PreviewTarget* target = nullptr) {
        sample = {};
        if (!length || length > MaxPacket) return E_INVALIDARG;
        if (hevc) {
            ID3D11Texture2D* texture = nullptr;
            UINT slice = 0;
            int w = 0, h = 0;
            scrollBase = nullptr;
            const HRESULT hr = live.api->decode(hevc, encoded, length, &texture, &slice, &w, &h);
            if (hr != S_OK) {
                // A buffered decoder cannot associate a repair with its output.
                delayedHevc = true;
                mixed.reset();
                return hr;
            }
            D3D11_TEXTURE2D_DESC desc{};
            texture->GetDesc(&desc);
            if (baseWidth != UINT(w) || baseHeight != UINT(h) || baseCoded != desc.Height)
                scroll.reset();
            scrollBase = texture;
            baseSlice = slice;
            baseWidth = w;
            baseHeight = h;
            baseCoded = desc.Height;
            return ReadSurface(texture, slice, w, desc.Height, h, desc.Format, destination, capacity, sample, target);
        }
        length = DecoderPictureLength(encoded, length);
        ComPtr<IMFMediaBuffer> buffer;
        TRY(MFCreateMemoryBuffer(length, &buffer));
        BYTE* raw = nullptr;
        TRY(buffer->Lock(&raw, nullptr, nullptr));
        std::memcpy(raw, encoded, length);
        buffer->Unlock();
        TRY(buffer->SetCurrentLength(length));
        ComPtr<IMFSample> frame;
        TRY(MFCreateSample(&frame));
        TRY(frame->AddBuffer(buffer.Get()));
        TRY(frame->SetSampleTime(time));
        const auto duration = frameDuration;
        TRY(frame->SetSampleDuration(duration));
        TRY(SubmitDecoderFrame<HRESULT>(MF_E_NOTACCEPTING, S_FALSE,
            [&] { return transform.codec->ProcessInput(transform.inputId, frame.Get(), 0); },
            [&] {
                PreviewSample drained{};
                const HRESULT result = Drain(destination, capacity, drained, target);
                // Keep a successful presentation if a later output was skipped by the swap chain.
                if (result == S_OK && !((sample.mode == 2 || sample.mode == 4) && drained.mode == 3)) sample = drained;
                return result;
            },
            [] { Sleep(1); }));
        const auto result = sample.width ? S_OK : Drain(destination, capacity, sample, target);
        time += duration;
        return result;
    }
};
}

static HRESULT CreateEncoder(UINT fps, UINT bitrate, bool useWindowsCapture, void** handle, UINT* failedStage,
    const wchar_t* display = nullptr, bool hevc = false, UINT maxWidth = MaxWidth, UINT maxHeight = MaxHeight,
    ID3D11Device** retained = nullptr, bool main420 = false, bool internet = false) {
    if (!handle || !failedStage || !fps || fps > MaxFps) return E_INVALIDARG;
    if (maxWidth < 2 || maxHeight < 2 || maxWidth > (hevc || main420 ? MaxHevcWidth : MaxWidth) ||
        maxHeight > (hevc || main420 ? MaxHevcHeight : MaxHeight)) return E_INVALIDARG;
    *handle = nullptr;
    *failedStage = static_cast<UINT>(EncoderStage::Com);
    Apartment apartment;
    TRY(apartment.result);
    std::unique_ptr<Encoder> codec(new (std::nothrow) Encoder);
    if (!codec) return E_OUTOFMEMORY;
    codec->main420 = main420;
    codec->internet = internet && !hevc;
    auto stage = EncoderStage::Com;
    ComPtr<ID3D11Device> previous;
    if (retained) previous.Attach(std::exchange(*retained, nullptr));
    const HRESULT result = codec->Init(fps, bitrate, useWindowsCapture, stage, display, hevc, maxWidth, maxHeight, previous.Get());
    *failedStage = SUCCEEDED(result) ? 0 : static_cast<UINT>(stage);
    TRY(result);
    if (retained) TRY(codec->gpu.d3d.CopyTo(retained));
    *handle = codec.release();
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateEncoderWithStage(
    UINT fps, UINT bitrate, void** handle, UINT* failedStage) {
    return CreateEncoder(fps, bitrate, false, handle, failedStage);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateGraphicsCaptureEncoderWithStage(
    UINT fps, UINT bitrate, void** handle, UINT* failedStage) {
    return CreateEncoder(fps, bitrate, true, handle, failedStage);
}

extern "C" __declspec(dllexport) BOOL __cdecl LanIsIndirectDisplay(const wchar_t* display) {
    MONITORINFOEXW primary{};
    if (!display) {
        primary.cbSize = sizeof(primary);
        if (!GetMonitorInfoW(MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY), &primary))
            return FALSE;
        display = primary.szDevice;
    }
    D3DKMT_OPENADAPTERFROMGDIDISPLAYNAME open{};
    if (wcsnlen_s(display, _countof(open.DeviceName)) >= _countof(open.DeviceName)) return FALSE;
    wcscpy_s(open.DeviceName, display);
    if (D3DKMTOpenAdapterFromGdiDisplayName(&open) < 0) return FALSE;
    D3DKMT_ADAPTERTYPE type{};
    D3DKMT_QUERYADAPTERINFO query{};
    query.hAdapter = open.hAdapter;
    query.Type = KMTQAITYPE_ADAPTERTYPE;
    query.pPrivateDriverData = &type;
    query.PrivateDriverDataSize = sizeof(type);
    const auto status = D3DKMTQueryAdapterInfo(&query);
    D3DKMT_CLOSEADAPTER close{open.hAdapter};
    D3DKMTCloseAdapter(&close);
    return status >= 0 && type.IndirectDisplayDevice;
}

extern "C" __declspec(dllexport) BOOL __cdecl LanGetSoleDisplayTarget(
    const wchar_t* display, LUID* adapter, UINT32* targetId) {
    // A cloned desktop can have one GDI screen but multiple active output paths.
    DISPLAYCONFIG_PATH_INFO path{};
    DISPLAYCONFIG_MODE_INFO modes[2]{};
    UINT32 paths = 1, modeCount = _countof(modes);
    if (!adapter || !targetId || QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &paths, &path,
        &modeCount, modes, nullptr) != ERROR_SUCCESS || paths != 1) return FALSE;
    if (display) {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME source{};
        source.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(source), path.sourceInfo.adapterId, path.sourceInfo.id};
        if (DisplayConfigGetDeviceInfo(&source.header) || _wcsicmp(display, source.viewGdiDeviceName)) return FALSE;
    }
    *adapter = path.targetInfo.adapterId;
    *targetId = path.targetInfo.id;
    return TRUE;
}

#include "TemporaryDisplay.h"

extern "C" __declspec(dllexport) HANDLE __cdecl LanBeginDisplayRequest() {
    REASON_CONTEXT reason{};
    reason.Version = POWER_REQUEST_CONTEXT_VERSION;
    reason.Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING;
    wchar_t description[] = L"Arcsec is streaming the selected display";
    reason.Reason.SimpleReasonString = description;
    HANDLE request = PowerCreateRequest(&reason);
    if (request == INVALID_HANDLE_VALUE) return nullptr;
    if (SetThreadExecutionState(ES_DISPLAY_REQUIRED) && PowerSetRequest(request, PowerRequestDisplayRequired))
        return request;
    CloseHandle(request);
    return nullptr;
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateHevc444Encoder(
    const wchar_t* display, UINT fps, UINT bitrate, BOOL windowsCapture, void** handle, UINT* failedStage) {
    return CreateEncoder(fps, bitrate, windowsCapture != FALSE, handle, failedStage, display, true);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateHevc444EncoderSized(
    const wchar_t* display, UINT fps, UINT bitrate, BOOL windowsCapture, UINT maxWidth, UINT maxHeight,
    void** handle, UINT* failedStage) {
    return CreateEncoder(fps, bitrate, windowsCapture != FALSE, handle, failedStage, display, true, maxWidth, maxHeight);
}

// The caller owns one COM reference and serializes complete encoder lifetimes.
// Only the D3D device can survive a session. Reopen capture on the current output.
extern "C" __declspec(dllexport) HRESULT __cdecl LanOpenVideoEncoder(
    const wchar_t* display, UINT fps, UINT bitrate, BOOL windowsCapture, UINT codec, UINT maxWidth, UINT maxHeight,
    ID3D11Device** device, void** handle, UINT* failedStage) {
    if (!device) return E_POINTER;
    return CreateEncoder(fps, bitrate, windowsCapture != FALSE, handle, failedStage,
        display, (codec & 3) == 1, maxWidth, maxHeight, device, (codec & 3) == 2, (codec & 4) != 0);
}

extern "C" __declspec(dllexport) UINT __cdecl LanFrameTiming(void* encoder) {
    return static_cast<Encoder*>(encoder)->frameTiming;
}

extern "C" __declspec(dllexport) UINT64 __cdecl LanTakeSourceCounts(void* encoder) {
    auto& counts = static_cast<Encoder*>(encoder)->sourceCounts;
    UINT64 packed = 0;
    for (UINT count : {counts.arrivals, counts.taken, counts.empty, counts.repeats,
                       counts.samples, counts.changes, counts.late})
        packed = (packed << 8) | std::min(count, 255U);
    counts = {};
    return packed;
}

// Resolution changes leave the desktop, capture session and D3D device intact.
// A new transform supplies a clean reference boundary and fresh parameter sets.
extern "C" __declspec(dllexport) HRESULT __cdecl LanResizeInternetHevc(
    void* encoder, UINT fps, UINT bitrate, BOOL reduced) {
    auto* enc = static_cast<Encoder*>(encoder);
    if (!enc || !enc->internet || !enc->main420 || !fps || fps > MaxFps ||
        bitrate < 1000000 || bitrate > 36000000) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    TRY(enc->SetSize(reduced ? 1280 : MaxWidth, reduced ? 720 : MaxHeight));
    enc->events.Reset();
    enc->transform = {};
    enc->convert = {};
    enc->reduceRefresh = {};
    enc->expandRefresh = {};
    enc->refreshPixels.Reset();
    enc->requests = enc->outputs = enc->graphicsInputsInFlight = 0;
    enc->scrollSubmitted = false;
    enc->sentFirst = enc->preparedDesktop = enc->skippedIdle = false;
    enc->lastGraphicsInput = {};
    enc->refreshTime = -1;
    auto stage = EncoderStage::Conversion;
    return enc->StartMediaEncoder(fps, bitrate, stage);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateDisplayEncoder(
    const wchar_t* display, UINT fps, UINT bitrate, BOOL windowsCapture, void** handle, UINT* failedStage) {
    if (!display || !*display) return E_INVALIDARG;
    return CreateEncoder(fps, bitrate, windowsCapture != FALSE, handle, failedStage, display);
}

// Android does not negotiate sparse desktop confirmations. Use only the
// WGC release signal and keep the existing pixel comparison and idle clock.
extern "C" __declspec(dllexport) BOOL __cdecl LanWaitForScrollFrame(void* encoder, UINT fps) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (codec && codec->scrollSubmitted) return TRUE;
    if (!codec || !codec->graphicsCapture || !codec->main420 || codec->preparedDesktop ||
        (fps != 60 && fps != 120)) return FALSE;
    // A late HEVC output already owns a slot. Drain it before sleeping
    // for another WGC callback or waiting on the managed send timer.
    if (codec->graphicsInputsInFlight) return fps == 120;
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::microseconds(1000000 / fps);
    codec->graphicsCapture->WaitUntil(deadline, nullptr, [] { return false; }, false, false,
        fps == 120 ? codec->nextScrollSlot - Encoder::scrollLead : Encoder::Clock::time_point::min());
    return TRUE;
}

// A paced datagram write can overlap one HEVC input. Do not wait for
// a surface, an input request or output here. The normal poll owns output.
extern "C" __declspec(dllexport) HRESULT __cdecl LanSubmitScrollFrame(void* encoder) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !codec->graphicsCapture || !codec->main420 || !codec->internet ||
        codec->preparedDesktop || codec->graphicsInputsInFlight || codec->scrollSubmitted ||
        Encoder::Clock::now() + Encoder::scrollLead < codec->nextScrollSlot) return S_FALSE;
    Apartment apartment;
    TRY(apartment.result);
    TRY(codec->ReadEncoderEvents());
    if (!codec->requests || codec->outputs) return S_FALSE;
    const HRESULT result = codec->Submit();
    codec->scrollSubmitted = result == S_OK;
    return result;
}

extern "C" __declspec(dllexport) void __cdecl LanWaitForInteractiveFrame(void* encoder, LONG64* press100ns) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !codec->graphicsCapture) return;
    codec->sparseVideo = true;
    if (codec->graphicsInputsInFlight) return;
    // A quiet desktop still needs periodic pictures for the viewer's freshness
    // check. Never wait for a new capture with a compressed packet outstanding.
    const auto since = codec->haveDesktop ? codec->lastGraphicsInput : std::chrono::steady_clock::now();
    codec->graphicsCapture->WaitUntil(since + codec->IdleRefresh(), press100ns,
        [codec] { return codec->RepeatedOnReturn(); }, codec->scroll && codec->scroll->movie);
}

extern "C" __declspec(dllexport) void __cdecl LanWaitForGraphicsCapture(void* encoder) {
    LanWaitForInteractiveFrame(encoder, nullptr);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCaptureCursor(void* encoder, BOOL enabled) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !codec->graphicsCapture) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    return codec->graphicsCapture->CaptureCursor(enabled != FALSE);
}

extern "C" __declspec(dllexport) BOOL __cdecl LanConfirmUnchanged(void* encoder) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !codec->graphicsCapture || !codec->sparseVideo ||
        !codec->haveDesktop || codec->graphicsInputsInFlight) return FALSE;
    Apartment apartment;
    if (FAILED(apartment.result)) return FALSE;
    if (!codec->graphicsCapture->Unchanged(codec->desktopWidth, codec->desktopHeight,
        [codec](ID3D11Texture2D* surface) { return codec->MatchesDesktop(surface); }) ||
        FAILED(codec->gpu.d3d->GetDeviceRemovedReason())) return FALSE;
    codec->lastGraphicsInput = std::chrono::steady_clock::now();
    codec->idleFrames = 2;
    return TRUE;
}

extern "C" __declspec(dllexport) UINT __cdecl LanReadMixedText(void* encoder, BYTE* bytes, UINT capacity) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !codec->hevc || !codec->graphicsCapture || codec->mixedUnavailable ||
        codec->width != codec->desktopWidth || codec->height != codec->desktopHeight) return 0;
    if (!codec->mixed) {
        auto& grids = MixedText::layouts;
        auto grid = std::find_if(std::begin(grids), std::end(grids),
            [codec](MixedText::Grid g) { return g.Fits(codec->width, codec->height); });
        if (grid == std::end(grids)) return 0;
        // The first call opts future submissions into tracking. Ordinary video
        // and peers without this capability allocate no comparison resources.
        codec->mixed.reset(new (std::nothrow) MixedText::Capture{});
        if (!codec->mixed || FAILED(codec->mixed->Create(codec->gpu, codec->desktop.Get(), *grid))) {
            codec->mixed.reset();
            codec->mixedUnavailable = true;
        }
        return 0;
    }
    return codec->mixed->Read(codec->gpu, bytes, capacity);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanLoadMixedText(void* decoder, const BYTE* bytes, UINT length) {
    auto* codec = static_cast<Decoder*>(decoder);
    if (!codec || !codec->hevc) return E_INVALIDARG;
    if (codec->delayedHevc) return S_FALSE;
    if (!codec->mixed) {
        if (!length) return S_OK;
        codec->mixed.reset(new (std::nothrow) MixedText::Display{});
        if (!codec->mixed) return E_OUTOFMEMORY;
    }
    return codec->mixed->Load(codec->gpu, bytes, length);
}

extern "C" __declspec(dllexport) UINT __cdecl LanCopyStillPixels(void* encoder, BYTE* pixels,
    UINT capacity, UINT* width) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !width) return 0;
    *width = codec->width;
    return codec->CopyStillPixels(pixels, capacity);
}

extern "C" __declspec(dllexport) BOOL __cdecl LanMaskStillText(UINT* pixels, UINT bytes, UINT width) {
    if (!pixels || !width || width > MaxHevcWidth || bytes % (4 * width) || bytes > MaxHevcHeight * width * 4)
        return FALSE;
    return MaskStillText(pixels, width, bytes / (4 * width));
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanShowStillText(void* decoder, HWND view,
    const BYTE* pixels, UINT bytes, UINT width, UINT height) {
    auto* codec = static_cast<Decoder*>(decoder);
    if (!codec || !pixels || !width || !height || width > MaxHevcWidth || height > MaxHevcHeight
        || bytes != 4 * width * height) return E_INVALIDARG;
    return codec->presenter.Refine(codec->gpu, view, pixels, width, height);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateEncoder(UINT fps, UINT bitrate, void** handle) {
    UINT stage = 0;
    return LanCreateEncoderWithStage(fps, bitrate, handle, &stage);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanPrepareScroll(
    void* encoder, BYTE* data, UINT capacity, UINT* length) {
    if (!encoder || !data || !length || capacity < DesktopScroll::RawLimit) return E_INVALIDARG;
    *length = 0;
    Apartment apartment;
    TRY(apartment.result);
    return static_cast<Encoder*>(encoder)->PrepareScroll(data, length);
}

extern "C" __declspec(dllexport) UINT __cdecl LanScrollWithoutRefresh(void* encoder, BYTE* data, UINT capacity) {
    auto* codec = static_cast<Encoder*>(encoder);
    if (!codec || !codec->preparedDesktop || !codec->scroll ||
        !data || capacity < DesktopScroll::RawLimit) return 0;
    return codec->scroll->Read(codec->gpu, data, true);
}

extern "C" __declspec(dllexport) void __cdecl LanCommitScroll(void* encoder) {
    auto* codec = static_cast<Encoder*>(encoder);
    codec->scroll->Commit();
    codec->preparedDesktop = false;
    codec->lastGraphicsInput = std::chrono::steady_clock::now();
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanEncodeFrame(void* encoder, BYTE* bytes, UINT capacity, UINT* length) {
    if (!encoder || !bytes || !length) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    bool submitted = false;
    return static_cast<Encoder*>(encoder)->Poll(bytes, capacity, length, submitted);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanEncodeFrameWithPointer(
    void* encoder, BYTE* bytes, UINT capacity, UINT* length, UINT* separatePointer) {
    if (!separatePointer) return E_INVALIDARG;
    *separatePointer = 0;
    const HRESULT result = LanEncodeFrame(encoder, bytes, capacity, length);
    if (result == S_OK)
        *separatePointer = static_cast<Encoder*>(encoder)->separatePointer ? 1U : 0U;
    return result;
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanEncodeFrameWithBudget(
    void* encoder, BYTE* bytes, UINT capacity, UINT budgetMs, UINT* length, UINT* separatePointer) {
    if (!encoder || !bytes || !length || !separatePointer || budgetMs > 25) return E_INVALIDARG;
    *length = *separatePointer = 0;
    Apartment apartment;
    TRY(apartment.result);
    auto* codec = static_cast<Encoder*>(encoder);
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(budgetMs);
    codec->skippedIdle = false;
    bool submitted = std::exchange(codec->scrollSubmitted, false);
    for (;;) {
        const HRESULT result = codec->Poll(bytes, capacity, length, submitted);
        if (result != S_FALSE) {
            if (result == S_OK) *separatePointer = codec->separatePointer ? 1U : 0U;
            return result;
        }
        const auto left = std::chrono::duration_cast<std::chrono::microseconds>(
            deadline - std::chrono::steady_clock::now()).count();
        // Distinguish a deliberately suppressed repeat from a late encoder.
        // An outstanding input can still produce a changed picture.
        if (codec->skippedIdle && !codec->graphicsInputsInFlight) return 2;
        // A repeat cannot cancel a previous HEVC input. Drain its output
        // inside this slot without asking WGC to capture the same slot again.
        if (codec->skippedIdle && codec->main420) submitted = true;
        if (left <= 0 || (codec->skippedIdle && !submitted)) {
            if (codec->graphicsInputsInFlight && codec->internet) ++codec->sourceCounts.late;
            return S_FALSE;
        }
        // Near the usual 4K120 output time, a full millisecond of polling
        // jitter can push the last datagram into the following capture slot.
        const int pollUs = codec->main420 && codec->graphicsCapture && budgetMs == 8 &&
            submitted && left <= 4500 ? 200 : 1000;
        codec->WaitForEncoder(static_cast<DWORD>(std::min<int64_t>(left, pollUs)));
    }
}

// Called on the encoder owner while waiting for send credit. Capture copies
// into the same desktop texture each time. Submit consumes it exactly once.
extern "C" __declspec(dllexport) HRESULT __cdecl LanStageInternetFrame(void* encoder) {
    auto* enc = static_cast<Encoder*>(encoder);
    if (!enc || !enc->internet) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    const HRESULT result = enc->Capture(nullptr);
    if (result == S_OK) enc->preparedDesktop = true;
    return result;
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanRequestKeyFrame(void* encoder) {
    auto* enc = static_cast<Encoder*>(encoder);
    if (!enc || !enc->internet || enc->hevc) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    ComPtr<ICodecAPI> settings;
    TRY(enc->transform.codec.As(&settings));
    HRESULT hr = TryCodecSetting(settings.Get(), CODECAPI_AVEncVideoForceKeyFrame, 1);
    if (hr == S_OK) enc->refreshTime = enc->nextTime;
    return hr;
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanSetEncoderBitrate(void* encoder, UINT bitrate) {
    if (!encoder || bitrate > 36000000) return E_INVALIDARG;
    auto* codec = static_cast<Encoder*>(encoder);
    if (bitrate < (codec->internet ? 1000000u : 3000000u)) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    ComPtr<ICodecAPI> settings;
    if (codec->hevc) return E_NOTIMPL;
    TRY(codec->transform.codec.As(&settings));
    if (!codec->internet) {
        const HRESULT supported = settings->IsModifiable(&CODECAPI_AVEncCommonMeanBitRate);
        if (supported != S_OK) return FAILED(supported) ? supported : MF_E_INVALIDREQUEST;
    }
    VARIANT value{};
    value.vt = VT_UI4;
    value.ulVal = bitrate;
    HRESULT hr = settings->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &value);
    if (hr == S_OK) codec->targetBitrate = bitrate;
    return hr;
}

extern "C" __declspec(dllexport) void __cdecl LanDestroyEncoder(void* encoder) {
    Apartment apartment;
    delete static_cast<Encoder*>(encoder);
}

static HRESULT CreateDecoder(void** handle, bool hevc) {
    if (!handle) return E_INVALIDARG;
    *handle = nullptr;
    Apartment apartment;
    TRY(apartment.result);
    std::unique_ptr<Decoder> codec(new (std::nothrow) Decoder);
    if (!codec) return E_OUTOFMEMORY;
    TRY(codec->Init(hevc));
    *handle = codec.release();
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateDecoder(void** handle) { return CreateDecoder(handle, false); }
extern "C" __declspec(dllexport) HRESULT __cdecl LanCreateHevc444Decoder(void** handle) { return CreateDecoder(handle, true); }

extern "C" __declspec(dllexport) BOOL __cdecl LanDecoderSupportsSparseVideo(void* decoder) {
    return decoder && static_cast<Decoder*>(decoder)->lowDelayDecode;
}

extern "C" __declspec(dllexport) BOOL __cdecl LanDecoderHasCurrentPicture(void* decoder) {
    auto* codec = static_cast<Decoder*>(decoder);
    return codec && (codec->hevc ? !codec->delayedHevc : codec->latestH264);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanDecodeFrame(void* decoder, const BYTE* encoded, UINT length,
    BYTE* pixels, UINT capacity, UINT* width, UINT* height) {
    if (!decoder || !encoded || !pixels || !width || !height) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    PreviewSample sample{};
    const HRESULT result = static_cast<Decoder*>(decoder)->Decode(encoded, length, pixels, capacity, sample);
    *width = sample.width;
    *height = sample.height;
    return result;
}

extern "C" __declspec(dllexport) BOOL __cdecl LanSupportsScroll(void* decoder) {
    auto* codec = static_cast<Decoder*>(decoder);
    D3D11_FEATURE_DATA_FORMAT_SUPPORT2 format{DXGI_FORMAT_B8G8R8A8_UNORM};
    return codec && codec->hevc && SUCCEEDED(codec->gpu.d3d->CheckFeatureSupport(
        D3D11_FEATURE_FORMAT_SUPPORT2, &format, sizeof(format))) &&
        (format.OutFormatSupport2 & D3D11_FORMAT_SUPPORT2_UAV_TYPED_STORE);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanReplayScroll(
    void* decoder, const BYTE* data, UINT length, BYTE* pixels, UINT capacity,
    HWND window, INT pointerX, INT pointerY, UINT lowLatency, PreviewSample* sample) {
    if (!decoder || !data || !pixels || !sample) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    const PreviewTarget target{window, pointerX, pointerY, lowLatency != 0};
    return static_cast<Decoder*>(decoder)->ReplayScroll(data, length, pixels, capacity, *sample,
        window ? &target : nullptr);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanDecodeFrameToWindowWithOptions(
    void* decoder, const BYTE* encoded, UINT length, BYTE* pixels, UINT capacity,
    HWND window, INT pointerX, INT pointerY, UINT lowLatency, PreviewSample* sample) {
    if (!decoder || !encoded || !pixels || !window || !sample) return E_INVALIDARG;
    Apartment apartment;
    TRY(apartment.result);
    const PreviewTarget target{window, pointerX, pointerY, lowLatency != 0};
    return static_cast<Decoder*>(decoder)->Decode(encoded, length, pixels, capacity, *sample, &target);
}

extern "C" __declspec(dllexport) HRESULT __cdecl LanDecodeFrameToWindow(
    void* decoder, const BYTE* encoded, UINT length, BYTE* pixels, UINT capacity,
    HWND window, INT pointerX, INT pointerY, PreviewSample* sample) {
    return LanDecodeFrameToWindowWithOptions(decoder, encoded, length, pixels, capacity,
        window, pointerX, pointerY, 0, sample);
}

extern "C" __declspec(dllexport) void __cdecl LanDestroyDecoder(void* decoder) {
    Apartment apartment;
    delete static_cast<Decoder*>(decoder);
}

// Keep the driver loaded briefly while switching codecs or reconnecting.
// Each new decoder still selects its own current default adapter and device.
extern "C" __declspec(dllexport) ID3D11Device* __cdecl LanRetireDecoder(void* decoder) {
    Apartment apartment;
    auto* codec = static_cast<Decoder*>(decoder);
    auto device = codec->gpu.d3d;
    delete codec;
    if (device->GetDeviceRemovedReason() != S_OK) return nullptr;
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    context->ClearState();
    context->Flush();
    return device.Detach();
}
