// Offscreen D3D11 test. Use the same generated shaders as LanShareGpu.dll.
#include "../Native/GpuVideo.cpp"
#include <cassert>
#include <random>

int main() {
    Apartment apartment;
    Device gpu;
    assert(gpu.Create() == S_OK);
    constexpr UINT w = 1920, h = 1080;
    ComPtr<ID3D11Texture2D> input, readback;
    assert(gpu.Texture(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_DEFAULT,
        D3D11_BIND_SHADER_RESOURCE, input) == S_OK);
    assert(gpu.Texture(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_USAGE_STAGING, 0, readback) == S_OK);

    DesktopScroll::Capture host;
    DesktopScroll::Display viewer;
    assert(host.Create(gpu, input.Get(), w, h) == S_OK);
    assert(viewer.Create(gpu, w, h, h) == S_OK);
    std::vector<BYTE> packet(DesktopScroll::RawLimit);
    std::vector<UINT> previous(w*h), next(w*h);
    auto* ctx = gpu.context.Get();
    auto check = [&](const std::vector<UINT>& expected) {
        ctx->CopyResource(readback.Get(), viewer.image[viewer.active].Get());
        D3D11_MAPPED_SUBRESOURCE m{};
        assert(ctx->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &m) == S_OK);
        for (UINT y = 0; y < h; ++y)
            assert(std::memcmp(static_cast<BYTE*>(m.pData) + y*m.RowPitch, expected.data() + y*w, w*4) == 0);
        ctx->Unmap(readback.Get(), 0);
    };

    // Correct a completely wrong initial reference, even with a skipped strip.
    std::mt19937 random(42);
    for (auto& pixel : previous) pixel = random();
    ctx->UpdateSubresource(viewer.image[0].Get(), 0, nullptr, next.data(), w*4, 0);
    ctx->UpdateSubresource(host.previous.Get(), 0, nullptr, previous.data(), w*4, 0);
    ctx->UpdateSubresource(input.Get(), 0, nullptr, previous.data(), w*4, 0);
    for (UINT column = 0; column < w/16 + 4; ++column) {
        auto length = host.Read(gpu, packet.data());
        if (column == 3) length = host.Read(gpu, packet.data(), true);
        // Other strips continue normally. Only the missing strip is
        // refreshed on the next pass.
        bool repaint = column != 3 && (column < w/16 || column == w/16 + 3);
        assert(length == host.cells + (repaint ? h*16*4 : 0));
        assert(viewer.Apply(gpu, nullptr, 0, packet.data(), length) == S_OK);
        host.Commit();
    }
    check(previous);

    // A tight compression budget can drop the refresh, never a changed pixel.
    host.RestartRefresh();
    for (UINT y = 0; y < h; ++y)
        for (UINT x = 0; x < w; ++x)
            next[y*w+x] = x < 639 ? previous[y*w+x] : y+5 < h ? previous[(y+5)*w+x] : random();
    next[w*230+1000] ^= 1;
    ctx->UpdateSubresource(input.Get(), 0, nullptr, next.data(), w*4, 0);
    auto length = host.Read(gpu, packet.data());
    auto compact = host.Read(gpu, packet.data(), true);
    assert(compact > host.cells && compact < length);
    assert(viewer.Apply(gpu, nullptr, 0, packet.data(), compact) == S_OK);
    host.Commit();
    assert(!host.refreshed[0]);
    check(next);
    packet[0] = 2; // One row above the top edge.
    assert(viewer.Apply(gpu, nullptr, 0, packet.data(), compact) == E_INVALIDARG);
}
