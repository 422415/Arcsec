// One 16 x 8 block per group. Each lane tests one possible vertical
// offset. A promising match still has to pass a full pixel comparison.
Texture2D<float4> previous : register(t0);
int displacement(uint code)
{
    return int((code + 1) / 2) * ((code & 1) ? 1 : -1);
}

#ifdef REPLAY
Buffer<uint> moves : register(t1);
RWTexture2D<unorm float4> output : register(u0);

[numthreads(16,8,1)]
void Replay(uint3 group : SV_GroupID, uint3 thread : SV_DispatchThreadID, uint i : SV_GroupIndex)
{
    uint w, h;
    previous.GetDimensions(w, h);
    uint code = moves[group.y * (w / 16) + group.x];
    if (code < 256) {
        output[thread.xy] = previous.Load(int3(thread.x, int(thread.y) + displacement(code), 0));
    } else {
        uint value = moves[(w / 16) * (h / 8) + (code - 256) * 128 + i];
        output[thread.xy] = float4(value >> 16 & 255, value >> 8 & 255, value & 255, value >> 24) / 255;
    }
}
#else
Texture2D<float4> current : register(t1);
RWBuffer<uint> blocks : register(u0);
groupshared uint different, candidate, mismatch, slot;

uint packPixel(float4 color)
{
    uint4 p = (uint4)round(color.bgra * 255);
    return p.x | (p.y << 8) | (p.z << 16) | (p.w << 24);
}

bool same(int3 pixel, int shift)
{
    return all(current.Load(pixel) == previous.Load(pixel + int3(0, shift, 0)));
}

[numthreads(16,8,1)]
void Find(uint3 group : SV_GroupID, uint3 thread : SV_DispatchThreadID, uint i : SV_GroupIndex)
{
    uint w, h;
    current.GetDimensions(w, h);
    uint index = 2 + group.y * (w / 16) + group.x;
    uint start = 2 + (w / 16) * (h / 8);
    int3 origin = int3(group.x * 16, group.y * 8, 0);
    int3 pixel = int3(thread.xy, 0);
    float4 color = current.Load(pixel);
    // Refresh one column of the lossy starting picture. Keep the original
    // motion result too, so a large photo can omit the optional refresh.
    if (group.x == blocks[1])
        blocks[start + (768 + group.y) * 128 + i] = packPixel(color);
    if (i == 0) { different = 0; candidate = 255; mismatch = 0; }
    GroupMemoryBarrierWithGroupSync();
    if (any(color != previous.Load(pixel))) InterlockedMax(different, i + 1);
    GroupMemoryBarrierWithGroupSync();
    if (different == 0) {
        if (i == 0) blocks[index] = 0;
        return;
    }

    int shift = displacement(i + 1);
    int row = origin.y + shift;
    bool possible = row >= 0 && row + 8 <= int(h);
    // Use a mismatching pixel to eliminate candidates on the next pass.
    // Bound work in repetitive regions. An unresolved block becomes literal.
    [loop] for (uint attempt = 0; attempt < 36; ++attempt) {
        uint key = different - 1;
        possible = possible && same(origin + int3(key % 16, key / 16, 0), shift)
            && same(origin + int3(15 - key % 16, key / 16, 0), shift);
        if (possible) InterlockedMin(candidate, i + 1);
        GroupMemoryBarrierWithGroupSync();
        if (candidate == 255) break;
        int dy = displacement(candidate);
        if (any(color != previous.Load(pixel + int3(0, dy, 0)))) InterlockedMax(mismatch, i + 1);
        GroupMemoryBarrierWithGroupSync();
        if (!mismatch) {
            if (i == 0) blocks[index] = candidate;
            return;
        }
        GroupMemoryBarrierWithGroupSync();
        if (i == 0) { different = mismatch; mismatch = 0; candidate = 255; }
        GroupMemoryBarrierWithGroupSync();
    }

    if (i == 0) {
        uint literal;
        InterlockedAdd(blocks[0], 1, literal);
        slot = literal;
        blocks[index] = 256 + literal;
    }
    GroupMemoryBarrierWithGroupSync();
    if (slot < 768) blocks[start + slot * 128 + i] = packPixel(color);
}
#endif
