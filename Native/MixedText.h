// The host compares consecutive source pictures, never decoded approximations.
#include "CompareTilesCode.h"

namespace MixedText {
constexpr UINT MaxColumns = MaxHevcWidth / DetailWidth, MaxRows = MaxHevcHeight / DetailHeight;
constexpr UINT MaxCells = MaxColumns * MaxRows, Bytes = DetailWidth * DetailHeight * 4;
constexpr UINT RawLimit = 30 * 135 + 128 * Bytes;
static_assert(MaxColumns == 60 && MaxRows == 270 && Bytes == 2048);
static_assert(1 + MaxCells + 120 * Bytes <= RawLimit);

// 1080p starts with a toggle (0 or 1). Larger layouts carry a one-byte
// tag. Fewer additions per picture keep the original packet bound.
struct Grid {
    UINT columns, rows;
    BYTE tag;
    UINT Cells() const { return columns * rows; }
    UINT Limit() const { return tag ? 120 : 128; }
    bool Fits(UINT width, UINT height) const {
        return columns * DetailWidth == width && rows * DetailHeight == height;
    }
};
constexpr Grid layouts[]{{30, 135, 0}, {40, 180, 2}, {60, 270, 3}};

struct Capture {
    static constexpr UINT Wait = 11, Active = Wait + 1, Skip = Wait + 2, First = Wait + 3;
    Grid grid{};
    ComPtr<ID3D11Texture2D> previous;
    ComPtr<ID3D11ShaderResourceView> views[2];
    ComPtr<ID3D11Buffer> result, readback;
    ComPtr<ID3D11UnorderedAccessView> output;
    ComPtr<ID3D11ComputeShader> compare;
    UINT header[2 * MaxRows + 1]{};
    BYTE valid[MaxCells]{};
    int64_t staged = -1, packet = -1;

    HRESULT Create(Device& gpu, ID3D11Texture2D* desktop, Grid layout) {
        grid = layout;
        auto* dev = gpu.d3d.Get();
        TRY(gpu.Texture(grid.columns * DetailWidth, grid.rows * DetailHeight, DXGI_FORMAT_B8G8R8A8_UNORM,
            D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE, previous));
        TRY(dev->CreateShaderResourceView(desktop, nullptr, &views[0]));
        TRY(dev->CreateShaderResourceView(previous.Get(), nullptr, &views[1]));
        D3D11_BUFFER_DESC d{};
        d.ByteWidth = sizeof(header) + grid.Cells() * 4 + Bytes * grid.Limit();
        d.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        TRY(dev->CreateBuffer(&d, nullptr, &result));
        D3D11_UNORDERED_ACCESS_VIEW_DESC u{};
        u.Format = DXGI_FORMAT_R32_UINT;
        u.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        u.Buffer.NumElements = d.ByteWidth / 4;
        TRY(dev->CreateUnorderedAccessView(result.Get(), &u, &output));
        d.Usage = D3D11_USAGE_STAGING;
        d.BindFlags = 0;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        TRY(dev->CreateBuffer(&d, nullptr, &readback));
        return dev->CreateComputeShader(CompareTilesCS, sizeof(CompareTilesCS), nullptr, &compare);
    }

    void Stage(Device& gpu, ID3D11Texture2D* source, int64_t pts) {
        auto* ctx = gpu.context.Get();
        if (staged < 0 || staged + 1 != pts) {
            UINT zeros[4]{};
            ctx->ClearUnorderedAccessViewUint(output.Get(), zeros);
            std::memset(valid, 0, sizeof(valid));
            std::memset(header, 0, sizeof(header));
        } else {
            D3D11_BOX prefix{0, 0, 0, sizeof(header), 1, 1};
            ctx->UpdateSubresource(result.Get(), 0, &prefix, header, 0, 0);
            ID3D11ShaderResourceView* sources[]{views[0].Get(), views[1].Get()};
            ctx->CSSetShader(compare.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 2, sources);
            ctx->CSSetUnorderedAccessViews(0, 1, output.GetAddressOf(), nullptr);
            ctx->Dispatch(grid.columns, grid.rows, 1);
            ID3D11UnorderedAccessView* none = nullptr;
            ctx->CSSetUnorderedAccessViews(0, 1, &none, nullptr);
            ID3D11ShaderResourceView* empty[2]{};
            ctx->CSSetShaderResources(0, 2, empty);
            ctx->CSSetShader(nullptr, nullptr, 0);
        }
        ctx->CopyResource(previous.Get(), source);
        ctx->CopyResource(readback.Get(), result.Get());
        ctx->Flush(); // Start the small readback while NVENC completes the picture.
        staged = pts;
    }

    UINT Read(Device& gpu, BYTE* dest, UINT capacity) {
        // Poll can already have submitted the next picture when this packet arrives.
        // In that case clear both caches and rebuild from the next matching pair.
        auto* ctx = gpu.context.Get();
        D3D11_MAPPED_SUBRESOURCE data{};
        if (!dest || capacity < RawLimit || staged < 0 || staged != packet ||
            FAILED(ctx->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &data))) {
            staged = -1;
            return 0;
        }
        uint64_t stable[MaxRows]{};
        UINT added = 0;
        BYTE* toggles = dest;
        if (grid.tag) *toggles++ = grid.tag;
        bool changed = false, any = false;
        const auto* slots = static_cast<const UINT*>(data.pData) + _countof(header);
        for (UINT t = 0; t < grid.Cells(); ++t) {
            const UINT state = slots[t];
            if (state >= Wait - 1 && state != Skip) stable[t / grid.columns] |= 1ull << (t % grid.columns);
            bool fresh = state >= First && state < First + grid.Limit();
            bool keep = fresh || (valid[t] && state == Active);
            toggles[t] = keep != (valid[t] != 0);
            if (fresh) {
                const UINT* src = slots + grid.Cells() + (state - First) * (Bytes / 4);
                std::memcpy(toggles + grid.Cells() + added * Bytes, src, Bytes);
                ++added;
            }
            changed |= toggles[t] != 0;
            any |= keep;
            valid[t] = keep;
        }
        ctx->Unmap(readback.Get(), 0);

        // Admit a tile next time only if it belongs to a stable 3 x 3 area.
        // Removal never waits for neighboring tiles.
        std::memset(header, 0, sizeof(header));
        for (UINT y = 0; y + 2 < grid.rows; ++y) {
            auto strip = stable[y] & stable[y + 1] & stable[y + 2];
            auto starts = strip & (strip >> 1) & (strip >> 2);
            auto cover = starts | (starts << 1) | (starts << 2);
            for (UINT row = y; row < y + 3; ++row) {
                header[1 + 2 * row] |= UINT(cover);
                header[2 + 2 * row] |= UINT(cover >> 32);
            }
        }
        if (!any) return 0;
        if (!changed) { dest[0] = 1; return 1; }
        return (grid.tag ? 1 : 0) + grid.Cells() + added * Bytes;
    }
};

// Each ordered HEVC picture clears the cache, confirms all current tiles
// (one byte), or toggles a set of tiles and supplies the newly active pixels.
struct Display {
    ComPtr<ID3D11Texture2D> exact;
    Grid grid{};
    BYTE active[MaxCells]{};
    D3D11_BOX boxes[MaxCells]{};
    UINT count = 0;

    HRESULT Load(Device& gpu, const BYTE* changes, UINT n) {
        if (!n) {
            std::memset(active, 0, sizeof(active));
            count = 0;
            return S_OK;
        }
        if (!changes || n > RawLimit) return E_INVALIDARG;
        if (n == 1) return changes[0] == 1 && count ? S_OK : E_INVALIDARG;
        const BYTE tag = changes[0] <= 1 ? 0 : changes[0];
        auto layout = std::find_if(std::begin(layouts), std::end(layouts), [tag](Grid g) { return g.tag == tag; });
        if (layout == std::end(layouts) || (count && grid.tag != tag)) return E_INVALIDARG;
        if (tag) { ++changes; --n; }
        if (n < layout->Cells() || n > layout->Cells() + layout->Limit() * Bytes) return E_INVALIDARG;
        UINT needed = layout->Cells();
        for (UINT t = 0; t < layout->Cells(); ++t) {
            if (changes[t] > 1) return E_INVALIDARG;
            if (changes[t] && !active[t]) needed += Bytes;
        }
        if (needed != n) return E_INVALIDARG;
        if (!exact || grid.tag != tag) {
            TRY(gpu.Texture(layout->columns * DetailWidth, layout->rows * DetailHeight,
                DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT, 0, exact));
            grid = *layout;
        }

        UINT at = grid.Cells();
        for (UINT t = 0; t < grid.Cells(); ++t) {
            if (!changes[t]) continue;
            active[t] ^= 1;
            if (!active[t]) continue;
            const UINT x = (t % grid.columns) * DetailWidth, y = (t / grid.columns) * DetailHeight;
            D3D11_BOX box{x, y, 0, x + DetailWidth, y + DetailHeight, 1};
            gpu.context->UpdateSubresource(exact.Get(), 0, &box, changes + at, 4 * DetailWidth, 0);
            at += Bytes;
        }

        // Merge horizontal runs and matching vertical spans into GPU copies.
        count = 0;
        UINT prev[MaxColumns]{};
        for (UINT row = 0; row < grid.rows; ++row) {
            for (UINT col = 0; col < grid.columns;) {
                if (!active[row * grid.columns + col]) { ++col; continue; }
                const UINT left = col;
                do { ++col; } while (col < grid.columns && active[row * grid.columns + col]);
                const UINT right = col * DetailWidth, top = row * DetailHeight;
                auto& last = prev[left];
                if (last && boxes[last - 1].bottom == top && boxes[last - 1].right == right) {
                    boxes[last - 1].bottom += DetailHeight;
                } else {
                    boxes[count++] = {left * DetailWidth, top, 0, right, top + DetailHeight, 1};
                    last = count;
                }
            }
        }
        return S_OK;
    }

    void Draw(Device& gpu, ID3D11Texture2D* target) {
        for (UINT i = 0; i < count; ++i) {
            const auto& b = boxes[i];
            gpu.context->CopySubresourceRegion(target, 0, b.left, b.top, 0, exact.Get(), 0, &b);
        }
    }
};
} // namespace MixedText
