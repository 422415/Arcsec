struct PreviewSample {
    UINT width = 0, height = 0;
    UINT mode = 0; // 0: no sample, 1: bitmap, 2: standard GPU, 3: busy or hidden, 4: low latency
    HRESULT presentationError = S_OK;
    double submitMilliseconds = 0;
};
static_assert(sizeof(PreviewSample) == 24, "PreviewSample must match the managed ABI");

constexpr HRESULT PreviewHidden = 2;

struct PreviewTarget {
    HWND window;
    INT pointerX, pointerY; // Negative coordinates denote an absent overlay.
    bool lowLatency;
};

#include "Chroma420Code.h"

// The H.264 decoder can return an array slice without shader bind flags.
// Copy just its visible NV12 region, leaving the decoder references alone.
struct Chroma420 {
    ComPtr<ID3D11Texture2D> nv12;
    ComPtr<ID3D11ShaderResourceView> y, uv;
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11UnorderedAccessView> target;

    HRESULT Create(Device& gpu, UINT w, UINT h, ComPtr<ID3D11Texture2D>& color) {
        auto* dev = gpu.d3d.Get();
        TRY(gpu.Texture(w, h, DXGI_FORMAT_NV12, D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE, nv12));
        D3D11_SHADER_RESOURCE_VIEW_DESC view{};
        view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        view.Texture2D.MipLevels = 1;
        view.Format = DXGI_FORMAT_R8_UNORM;
        TRY(dev->CreateShaderResourceView(nv12.Get(), &view, &y));
        view.Format = DXGI_FORMAT_R8G8_UNORM;
        TRY(dev->CreateShaderResourceView(nv12.Get(), &view, &uv));
        TRY(dev->CreateComputeShader(Chroma420CS, sizeof(Chroma420CS), nullptr, &shader));
        TRY(gpu.Texture(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT,
            D3D11_BIND_RENDER_TARGET | D3D11_BIND_UNORDERED_ACCESS, color));
        return dev->CreateUnorderedAccessView(color.Get(), nullptr, &target);
    }

    void Draw(Device& gpu, ID3D11Texture2D* frame, UINT slice, UINT w, UINT h) {
        auto* ctx = gpu.context.Get();
        D3D11_BOX visible{0, 0, 0, w, h, 1};
        ctx->CopySubresourceRegion(nv12.Get(), 0, 0, 0, 0, frame, slice, &visible);
        ID3D11ShaderResourceView* planes[]{y.Get(), uv.Get()};
        ctx->CSSetShader(shader.Get(), nullptr, 0);
        ctx->CSSetShaderResources(0, 2, planes);
        ctx->CSSetUnorderedAccessViews(0, 1, target.GetAddressOf(), nullptr);
        ctx->Dispatch((w+31)/32, (h+31)/32, 1);
        ID3D11UnorderedAccessView* none = nullptr;
        ID3D11ShaderResourceView* empty[2]{};
        ctx->CSSetUnorderedAccessViews(0, 1, &none, nullptr);
        ctx->CSSetShaderResources(0, 2, empty);
        ctx->CSSetShader(nullptr, nullptr, 0);
    }
};

class GpuPresenter {
    using WaitHandle = std::unique_ptr<void, decltype(&CloseHandle)>;
    ComPtr<IDXGISwapChain2> swap;
    WaitHandle ready{nullptr, CloseHandle};
    ComPtr<ID3D11Texture2D> color;
    Chroma420 chroma;
    Converter converter;
    ComPtr<ID3D11DeviceContext1> cursorContext;
    ComPtr<ID3D11RenderTargetView> cursorTarget;
    UINT windowWidth = 0, windowHeight = 0, sourceWidth = 0, sourceHeight = 0, pictureHeight = 0;
    DXGI_FORMAT sourceFormat = DXGI_FORMAT_UNKNOWN;
    UINT swapFlags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    RECT picture{};
    bool permitHeld = false, tearing = false;

    HRESULT CreateSwap(Device& gpu, HWND window, UINT width, UINT height, bool lowLatency) {
        DWORD owner = 0;
        if (!GetWindowThreadProcessId(window, &owner) || owner != GetCurrentProcessId())
            return E_HANDLE;
        ComPtr<IDXGIDevice> device;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        TRY(gpu.d3d.As(&device));
        TRY(device->GetAdapter(&adapter));
        TRY(adapter->GetParent(IID_PPV_ARGS(&factory)));
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width;
        desc.Height = height;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        // A late flip and its successor can arrive back to back. Reserve
        // a writable buffer in both modes without blocking the decoder.
        desc.BufferCount = 3;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        desc.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
        ComPtr<IDXGIFactory5> features;
        BOOL supported = FALSE;
        if (lowLatency && SUCCEEDED(factory.As(&features))
            && SUCCEEDED(features->CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING, &supported, sizeof(supported)))
            && supported) {
            desc.Flags |= DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING;
        }
        ComPtr<IDXGISwapChain1> created;
        HRESULT result = factory->CreateSwapChainForHwnd(gpu.d3d.Get(), window, &desc, nullptr, nullptr, &created);
        if (FAILED(result) && (desc.Flags & DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING)) {
            desc.Flags &= ~DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING;
            result = factory->CreateSwapChainForHwnd(gpu.d3d.Get(), window, &desc, nullptr, nullptr,
                created.ReleaseAndGetAddressOf());
        }
        TRY(result);
        TRY(created.As(&swap));
        swapFlags = desc.Flags;
        tearing = (swapFlags & DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING) != 0;
        factory->MakeWindowAssociation(window, DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER);
        TRY(swap->SetMaximumFrameLatency(2));
        ready.reset(swap->GetFrameLatencyWaitableObject());
        if (!ready) return E_FAIL;
        return S_OK;
    }

    HRESULT Resize(Device& gpu, const PreviewTarget& target, UINT width, UINT height, UINT inWidth,
        UINT inHeight, UINT visibleHeight, UINT fps, DXGI_FORMAT format) {
        if (!swap)
            TRY(CreateSwap(gpu, target.window, width, height, target.lowLatency));
        else if (width != windowWidth || height != windowHeight) {
            gpu.context->Flush();
            TRY(swap->ResizeBuffers(0, width, height, DXGI_FORMAT_UNKNOWN, swapFlags));
        }

        pictureHeight = visibleHeight;
        sourceFormat = format;
        // This target holds the converted picture and the cursor on the decoder's D3D context.
        cursorTarget.Reset();
        chroma = {};
        if (format == DXGI_FORMAT_NV12 && width == inWidth && height == visibleHeight &&
            !(width % 2 || height % 2) && SUCCEEDED(chroma.Create(gpu, width, height, color))) {
            picture = RECT{0, 0, LONG(width), LONG(height)};
            windowWidth = sourceWidth = width;
            windowHeight = height;
            sourceHeight = inHeight;
            return S_OK;
        }
        // Scaled pictures and devices without typed BGRA stores use the video processor.
        chroma = {};
        TRY(gpu.Texture(width, height, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT, D3D11_BIND_RENDER_TARGET, color));
        if (format == DXGI_FORMAT_B8G8R8A8_UNORM && width == inWidth && height == visibleHeight) {
            picture = RECT{0, 0, LONG(width), LONG(height)};
            windowWidth = sourceWidth = width;
            windowHeight = sourceHeight = height;
            return S_OK;
        }
        TRY(converter.Create(gpu, inWidth, inHeight, width, height, fps,
            format, DXGI_FORMAT_B8G8R8A8_UNORM));

        const auto scale = std::min(float(width) / inWidth, float(height) / visibleHeight);
        const LONG fitWidth = std::max(1L, static_cast<LONG>(inWidth * scale));
        const LONG fitHeight = std::max(1L, static_cast<LONG>(visibleHeight * scale));
        const LONG left = (static_cast<LONG>(width) - fitWidth) / 2;
        const LONG top = (static_cast<LONG>(height) - fitHeight) / 2;
        picture = RECT{left, top, left + fitWidth, top + fitHeight};
        const RECT source{0, 0, static_cast<LONG>(inWidth), static_cast<LONG>(visibleHeight)};
        converter.context->VideoProcessorSetStreamSourceRect(converter.processor.Get(), 0, TRUE, &source);
        converter.context->VideoProcessorSetStreamDestRect(converter.processor.Get(), 0, TRUE, &picture);
        D3D11_VIDEO_COLOR black{};
        black.RGBA.A = 1.0f;
        converter.context->VideoProcessorSetOutputBackgroundColor(converter.processor.Get(), FALSE, &black);
        windowWidth = width;
        windowHeight = height;
        sourceWidth = inWidth;
        sourceHeight = inHeight;
        return S_OK;
    }

    HRESULT DrawPointer(Device& gpu, INT x, INT y) {
        if (x < 0 || x > 65535 || y < 0 || y > 65535) return S_OK;
        if (!cursorTarget) {
            D3D11_FEATURE_DATA_D3D11_OPTIONS options{};
            TRY(gpu.d3d->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS, &options, sizeof(options)));
            if (!options.ClearView) return DXGI_ERROR_UNSUPPORTED;
            TRY(gpu.context.As(&cursorContext));
            TRY(gpu.d3d->CreateRenderTargetView(color.Get(), nullptr, &cursorTarget));
        }

        const LONG atX = picture.left + static_cast<LONG>((INT64(x) * (picture.right - picture.left - 1) + 32767) / 65535);
        const LONG atY = picture.top + static_cast<LONG>((INT64(y) * (picture.bottom - picture.top - 1) + 32767) / 65535);
        RECT outline[22]{}, fill[22]{};
        UINT edges = 0, inside = 0;
        auto add = [&](RECT* rects, UINT& count, LONG left, LONG right, LONG y) {
            LONG first = std::max(picture.left, atX + left);
            LONG last = std::min(picture.right, atX + right);
            if (first < last && y < picture.bottom)
                rects[count++] = RECT{first, y, last, y + 1};
        };
        for (LONG row = 0; row < 22; ++row) {
            const LONG left = row < 15 ? 0 : 4 + (row - 15) / 2;
            const LONG right = row < 14 ? row + 2 : row < 17 ? 10 : 10 + (row - 17) / 2;
            add(outline, edges, left, right, atY + row);
            if (row > 1 && row < 21)
                add(fill, inside, left + 1, right - 1, atY + row);
        }
        const FLOAT dark[]{0.03f, 0.03f, 0.03f, 1.0f};
        const FLOAT white[]{1.0f, 1.0f, 1.0f, 1.0f};
        if (edges) cursorContext->ClearView(cursorTarget.Get(), dark, outline, edges);
        if (inside) cursorContext->ClearView(cursorTarget.Get(), white, fill, inside);
        return S_OK;
    }

public:
    bool LowLatencyActive() const { return tearing; }
    bool DisableLowLatency() {
        return std::exchange(tearing, false);
    }

    HRESULT Present(Device& gpu, ID3D11Texture2D* frame, UINT slice, UINT width,
        UINT codedHeight, UINT visibleHeight, UINT fps, DXGI_FORMAT format, const PreviewTarget& target,
        MixedText::Display* mixed) {
        RECT client{};
        if (!GetClientRect(target.window, &client)) return E_HANDLE;
        const UINT w = static_cast<UINT>(client.right);
        const UINT h = static_cast<UINT>(client.bottom);
        if (w == 0 || h == 0 || IsIconic(GetAncestor(target.window, GA_ROOT))) return PreviewHidden;
        if (w > 8192 || h > 8192) return E_INVALIDARG;
        const bool copy = format == DXGI_FORMAT_B8G8R8A8_UNORM && w == width && h == visibleHeight;
        if (!swap || w != windowWidth || h != windowHeight || width != sourceWidth ||
            visibleHeight != pictureHeight || (!copy && (codedHeight != sourceHeight || sourceFormat != format)))
            TRY(Resize(gpu, target, w, h, width, codedHeight, visibleHeight, fps, format));
        if (!permitHeld) {
            const DWORD wait = WaitForSingleObject(ready.get(), 0);
            if (wait == WAIT_TIMEOUT) return S_FALSE;
            if (wait != WAIT_OBJECT_0) return E_FAIL;
            permitHeld = true;
        }

        if (copy) gpu.context->CopyResource(color.Get(), frame);
        else if (chroma.target) chroma.Draw(gpu, frame, slice, w, h);
        else TRY(converter.Blit(frame, slice, color.Get()));
        if (mixed && width == w && visibleHeight == h && mixed->grid.Fits(w, h))
            mixed->Draw(gpu, color.Get());
        TRY(DrawPointer(gpu, target.pointerX, target.pointerY));
        return Show(gpu);
    }

    // Refine only the converted presentation. The decoder reference texture
    // stays untouched, and the next decoded picture replaces every pixel.
    HRESULT Refine(Device& gpu, HWND view, const BYTE* pixels, UINT width, UINT height) {
        RECT client{};
        if (!swap || !color || width != windowWidth || height != windowHeight || width != sourceWidth
            || !GetClientRect(view, &client) || client.right != LONG(width) || client.bottom != LONG(height))
            return S_FALSE;
        if (!permitHeld && WaitForSingleObject(ready.get(), 0) != WAIT_OBJECT_0) return S_FALSE;
        permitHeld = true;
        for (UINT y = 0; y < height; y += DetailHeight) {
            UINT x = 0;
            while (x < width) {
                auto covered = [&]() { return pixels[4 * (y*width + x) + 3] != 0; };
                if (!covered()) { x += DetailWidth; continue; }
                UINT left = x;
                do { x += DetailWidth; } while (x < width && covered());
                D3D11_BOX region{left, y, 0, std::min(x, width), std::min(y+DetailHeight, height), 1};
                gpu.context->UpdateSubresource(color.Get(), 0, &region, pixels + 4 * (y*width + left), width * 4, 0);
            }
        }
        return Show(gpu);
    }

private:
    HRESULT Show(Device& gpu) {
        ComPtr<ID3D11Texture2D> backbuffer;
        TRY(swap->GetBuffer(0, IID_PPV_ARGS(&backbuffer)));
        gpu.context->CopyResource(backbuffer.Get(), color.Get());
        // Interval zero lets the compositor retire an obsolete flip when
        // the stream outruns the screen. Tearing remains an explicit opt-in.
        const UINT flags = DXGI_PRESENT_DO_NOT_WAIT | (tearing ? DXGI_PRESENT_ALLOW_TEARING : 0);
        HRESULT result = swap->Present(0, flags);
        if (tearing && (result == DXGI_ERROR_INVALID_CALL || result == DXGI_ERROR_UNSUPPORTED || result == E_INVALIDARG)) {
            DisableLowLatency();
            result = swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
        }
        // A busy Present did not enqueue a frame. Retry the next decoded frame using the same permit.
        if (result == DXGI_ERROR_WAS_STILL_DRAWING) return S_FALSE;
        permitHeld = false;
        return result == DXGI_STATUS_OCCLUDED ? S_FALSE : result;
    }
};
