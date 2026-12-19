// A scroll frame refers to the last *desktop*, independently of the last
// HEVC reference picture. Both advance on the same ordered TLS stream.
#include "FindScrollCode.h"
#include "ReplayScrollCode.h"

namespace DesktopScroll {
constexpr UINT Pixels = 16 * 8, Capacity = 768, Bytes = Pixels * 4;
constexpr UINT RawLimit = MaxHevcWidth * MaxHevcHeight / Pixels + Capacity * Bytes;

bool Fits(UINT width, UINT height) {
    return width && height && width <= MaxHevcWidth && height <= MaxHevcHeight
        && width % 64 == 0 && height % 8 == 0; // Keep literal words aligned.
}

void Dispatch(Device& gpu, ID3D11ComputeShader* shader, ID3D11ShaderResourceView* previous,
              ID3D11ShaderResourceView* source, ID3D11UnorderedAccessView* target, UINT w, UINT h) {
    auto* ctx = gpu.context.Get();
    ID3D11ShaderResourceView* inputs[]{previous, source};
    ctx->CSSetShader(shader, nullptr, 0);
    ctx->CSSetShaderResources(0, 2, inputs);
    ctx->CSSetUnorderedAccessViews(0, 1, &target, nullptr);
    ctx->Dispatch(w / 16, h / 8, 1);
    ID3D11UnorderedAccessView* none = nullptr;
    ID3D11ShaderResourceView* empty[2]{};
    ctx->CSSetUnorderedAccessViews(0, 1, &none, nullptr);
    ctx->CSSetShaderResources(0, 2, empty);
    ctx->CSSetShader(nullptr, nullptr, 0);
}

struct Capture {
    ComPtr<ID3D11Texture2D> previous;
    ComPtr<ID3D11ShaderResourceView> prior, current;
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11Buffer> result, readback;
    ComPtr<ID3D11UnorderedAccessView> output;
    UINT width{}, height{}, cells{};
    UINT column{};
    std::bitset<MaxHevcWidth / 16> refreshed;
    bool includedRefresh{};

    // Restrict the timing probe to runs of changing blocks. Scrolling
    // text can otherwise hide repeated pictures in a nearby movie.
    static constexpr UINT ProbeRows = 8;
    static_assert(MaxHevcWidth <= 64 * 64);
    uint64_t motion[ProbeRows]{};
    bool movie{}, sampleVideo{};

    void LocateMotion(const UINT* src) {
        movie = false;
        if (src[0] <= Capacity) return;
        UINT dense = 0;
        for (UINT i = 0; i < ProbeRows; ++i) {
            const UINT line = height * (2*i+1) / (2*ProbeRows);
            const UINT* row = src + 2 + (line/8)*(width/16);
            uint64_t mask = 0;
            for (UINT x = 0; x < width/16; x += 4) {
                if (row[x] >= 256 && row[x+1] >= 256 && row[x+2] >= 256 && row[x+3] >= 256) {
                    mask |= uint64_t(1) << (x/4);
                    ++dense;
                }
            }
            motion[i] = mask;
        }
        movie = true;
        // One stray block or pointer is insufficient to infer video timing.
        sampleVideo = dense >= 8;
    }

    bool SameRegion(const BYTE* lines, UINT pitch) const {
        if (!sampleVideo) return false;
        for (UINT i = 0; i < ProbeRows; ++i, lines += 2*pitch)
            for (uint64_t mask = motion[i], x = 0; mask; mask >>= 1, x += 64*4)
                if ((mask & 1) && std::memcmp(lines + x, lines + x + pitch, 64*4) != 0)
                    return false;
        return true;
    }

    HRESULT Create(Device& gpu, ID3D11Texture2D* desktop, UINT w, UINT h) {
        if (!Fits(w, h)) return E_INVALIDARG;
        width = w; height = h; cells = w * h / Pixels;
        auto* dev = gpu.d3d.Get();
        TRY(gpu.Texture(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE, previous));
        TRY(dev->CreateShaderResourceView(previous.Get(), nullptr, &prior));
        TRY(dev->CreateShaderResourceView(desktop, nullptr, &current));
        D3D11_BUFFER_DESC d{};
        d.ByteWidth = 4 * (2 + cells) + Bytes * (Capacity + height / 8);
        d.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        TRY(dev->CreateBuffer(&d, nullptr, &result));
        D3D11_UNORDERED_ACCESS_VIEW_DESC view{};
        view.Format = DXGI_FORMAT_R32_UINT;
        view.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        view.Buffer.NumElements = d.ByteWidth / 4;
        TRY(dev->CreateUnorderedAccessView(result.Get(), &view, &output));
        d.Usage = D3D11_USAGE_STAGING;
        d.BindFlags = 0;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        TRY(dev->CreateBuffer(&d, nullptr, &readback));
        return dev->CreateComputeShader(FindScrollCS, sizeof(FindScrollCS), nullptr, &shader);
    }

    // One byte per block. 0 keeps it, 1..128 translate it, 255 replaces it.
    // Store differences between successive packed BGR values. Keeping the
    // usually constant alpha plane separate gives Brotli longer matches.
    UINT Pack(const UINT* src, BYTE* data, bool refresh) {
        const UINT count = src[0], x = src[1], columns = width / 16;
        src += 2;
        includedRefresh = false;
        if (count > Capacity) return 0;
        // A vertical copy can never move an error into a different column.
        // After one sweep, every refreshed column is exact until the next
        // full video picture. Never displace an essential literal for this.
        UINT total = count;
        if (refresh && x < columns) {
            for (UINT i = x; i < cells; i += columns)
                if (src[i] <= 128) ++total;
            if (total <= Capacity) includedRefresh = true;
            else total = count;
        }
        UINT appended = 0, last = 0;
        BYTE* rgb = data + cells;
        BYTE* alpha = rgb + 3 * total * Pixels;
        for (UINT i = 0; i < cells; ++i) {
            const UINT mode = src[i];
            const bool repaint = includedRefresh && i % columns == x;
            if (!repaint && mode <= 128) {
                data[i] = BYTE(mode);
                continue;
            }
            if ((!repaint && mode - 256 >= count) || appended >= total) return 0;
            data[i] = 255;
            const UINT slot = repaint ? Capacity + i / columns : mode - 256;
            const auto* block = src + cells + slot * Pixels;
            for (UINT k = 0; k < Pixels; ++k) {
                const UINT next = block[k];
                const UINT diff = next - last;
                *rgb++ = BYTE(diff);
                *rgb++ = BYTE(diff >> 8);
                *rgb++ = BYTE(diff >> 16);
                *alpha++ = BYTE(next >> 24);
                last = next;
            }
            ++appended;
        }
        return appended == total ? cells + Bytes * total : 0;
    }

    void RestartRefresh() {
        refreshed.reset();
        column = 0;
    }

    // Compression can retry this picture without the strip. Revisit any
    // unsent strips on the next sweep so one photo cannot block other text.
    void Commit() {
        if (includedRefresh) refreshed[column] = true;
        if (++column == width / 16) column = 0;
    }

    UINT Read(Device& gpu, BYTE* data, bool retry = false, bool trackVideo = false) {
        auto* ctx = gpu.context.Get();
        if (!retry) {
            const UINT control[]{0, refreshed[column] ? width / 16 : column};
            const D3D11_BOX prefix{0, 0, 0, sizeof(control), 1, 1};
            ctx->UpdateSubresource(result.Get(), 0, &prefix, control, 0, 0);
            Dispatch(gpu, shader.Get(), prior.Get(), current.Get(), output.Get(), width, height);
            ctx->CopyResource(readback.Get(), result.Get());
        } else if (!includedRefresh) return 0;
        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (FAILED(ctx->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &mapped))) return 0;
        if (trackVideo) LocateMotion(static_cast<const UINT*>(mapped.pData));
        const UINT bytes = Pack(static_cast<const UINT*>(mapped.pData), data, !retry);
        ctx->Unmap(readback.Get(), 0);
        return bytes;
    }
};

struct Display {
    // The predictor must never include the locally drawn pointer, a scaled
    // window, or a still-text overlay. Advance even when Present is busy.
    ComPtr<ID3D11Texture2D> image[2];
    ComPtr<ID3D11ShaderResourceView> view[2], commands;
    ComPtr<ID3D11UnorderedAccessView> output[2];
    ComPtr<ID3D11Buffer> upload;
    ComPtr<ID3D11ComputeShader> shader;
    Converter convert;
    UINT width{}, height{}, codedHeight{}, cells{}, active{};

    HRESULT Create(Device& gpu, UINT w, UINT h, UINT coded) {
        if (!Fits(w, h) || coded < h) return E_INVALIDARG;
        width = w; height = h; codedHeight = coded; cells = w * h / Pixels;
        auto* dev = gpu.d3d.Get();
        for (int i = 0; i < 2; ++i) {
            TRY(gpu.Texture(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT,
                D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_RENDER_TARGET, image[i]));
            TRY(dev->CreateShaderResourceView(image[i].Get(), nullptr, &view[i]));
            TRY(dev->CreateUnorderedAccessView(image[i].Get(), nullptr, &output[i]));
        }
        D3D11_BUFFER_DESC d{};
        d.Usage = D3D11_USAGE_DYNAMIC;
        d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        d.ByteWidth = cells * 4 + Capacity * Bytes;
        TRY(dev->CreateBuffer(&d, nullptr, &upload));
        D3D11_SHADER_RESOURCE_VIEW_DESC srv{};
        srv.Format = DXGI_FORMAT_R32_UINT;
        srv.ViewDimension = D3D11_SRV_DIMENSION_BUFFER;
        srv.Buffer.NumElements = d.ByteWidth / 4;
        TRY(dev->CreateShaderResourceView(upload.Get(), &srv, &commands));
        TRY(dev->CreateComputeShader(ReplayScrollCS, sizeof(ReplayScrollCS), nullptr, &shader));
        TRY(convert.Create(gpu, w, coded, w, h, 60, DXGI_FORMAT_AYUV, DXGI_FORMAT_B8G8R8A8_UNORM));
        const RECT source{0, 0, LONG(w), LONG(h)};
        convert.context->VideoProcessorSetStreamSourceRect(convert.processor.Get(), 0, TRUE, &source);
        return S_OK;
    }

    bool Unpack(const BYTE* data, UINT length, UINT* dest) const {
        if (length < cells || length > cells + Capacity * Bytes) return false;
        UINT count = 0;
        for (UINT i = 0; i < cells; ++i) {
            const UINT mode = data[i];
            if (mode == 255) {
                dest[i] = 256 + count++;
                continue;
            }
            if (mode > 128) return false;
            if (mode) {
                const int dy = int((mode + 1) / 2) * ((mode & 1) ? 1 : -1);
                const int y = int(i / (width / 16)) * 8 + dy;
                if (y < 0 || y + 8 > int(height)) return false;
            }
            dest[i] = mode;
        }
        if (length != cells + count * Bytes) return false;
        const BYTE* rgb = data + cells;
        const BYTE* alpha = rgb + count * Pixels * 3;
        UINT last = 0;
        for (UINT i = 0; i < count * Pixels; ++i, rgb += 3) {
            last = (last + rgb[0] + (UINT(rgb[1]) << 8) + (UINT(rgb[2]) << 16)) & 0xffffff;
            dest[cells + i] = last | (UINT(alpha[i]) << 24);
        }
        return true;
    }

    HRESULT Apply(Device& gpu, ID3D11Texture2D* base, UINT slice, const BYTE* data, UINT length) {
        D3D11_MAPPED_SUBRESOURCE mapped{};
        TRY(gpu.context->Map(upload.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped));
        const bool valid = Unpack(data, length, static_cast<UINT*>(mapped.pData));
        gpu.context->Unmap(upload.Get(), 0);
        if (!valid) return E_INVALIDARG;
        if (base) TRY(convert.Blit(base, slice, image[active].Get()));
        Dispatch(gpu, shader.Get(), view[active].Get(), commands.Get(), output[1 - active].Get(), width, height);
        active = 1 - active;
        return S_OK;
    }
};
}
