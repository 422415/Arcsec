// Compare the two WGC textures exactly. Only pixels for new tiles leave the GPU.
Texture2D<float4> live : register(t0);
Texture2D<float4> prior : register(t1);
RWBuffer<uint> tiles : register(u0); // counter, row masks, tile states, new BGRA pixels
groupshared uint changed, palette[256], slot, eligible, colors, flat;
// Each group processes one 64 x 8 tile. The header reserves two 32-bit
// masks per row, enough for 60 columns and 270 rows at 3840 x 2160.
// Lower values count equal pictures. Active reuses the viewer copy.
// Skip is a high-color tile. First and above index this picture's new pixels.
static const uint Header = 1 + 2 * 270;
static const uint WaitFrames = 11;
static const uint Active = WaitFrames + 1, Skip = WaitFrames + 2, First = WaitFrames + 3;
[numthreads(64,2,1)]
void main(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID, uint i : SV_GroupIndex)
{
    uint width, height;
    live.GetDimensions(width, height);
    uint columns = width / 64, cells = columns * (height / 8);
    uint cell = Header + group.y * columns + group.x;
    if (i == 0) changed = 0;
    GroupMemoryBarrierWithGroupSync();
    uint pixels[4];
    bool dirty = false;
    [unroll] for (uint k = 0; k < 4; ++k) {
        int3 xy = int3(group.x*64+thread.x, group.y*8+thread.y+2*k, 0);
        float4 value = live.Load(xy);
        dirty = dirty || any(value != prior.Load(xy));
        uint4 p = (uint4)round(value.bgra * 255.0);
        pixels[k] = p.x | (p.y<<8) | (p.z<<16) | (p.w<<24);
    }
    if (dirty) InterlockedOr(changed, 1);
    GroupMemoryBarrierWithGroupSync();
    if (i == 0) {
        uint age = tiles[cell];
        eligible = tiles[1 + group.y*2 + group.x/32] & (1u << (group.x % 32));
        slot = changed ? 0 : age == Skip ? Skip : age >= Active ? Active : min(WaitFrames, age + 1);
    }
    GroupMemoryBarrierWithGroupSync();
    if (slot == WaitFrames && eligible) {
        // Match StillTextTile on 64 x 8 tiles. Anti-aliased letters can
        // exceed the palette limit but share a common background.
        palette[i] = 0;
        palette[i+128] = 0;
        if (i == 0) { colors = 0; flat = 0; }
        GroupMemoryBarrierWithGroupSync();
        uint fresh = 0;
        [unroll] for (uint j = 0; j < 4; ++j) {
            uint index = (pixels[j]*2654435761u)>>24;
            uint old;
            InterlockedAdd(palette[index], 1, old);
            if (old == 0) ++fresh;
            if (old == 170) InterlockedOr(flat, 1); // At least a third of 512.
        }
        if (fresh) InterlockedAdd(colors, fresh);
        GroupMemoryBarrierWithGroupSync();
        if (i == 0) {
            if (colors > 32 && !flat) slot = Skip;
            else {
                uint id;
                InterlockedAdd(tiles[0], 1, id);
                if (id < (columns == 30 ? 128u : 120u)) slot = First + id;
            }
        }
        GroupMemoryBarrierWithGroupSync();
        if (slot >= First) {
            [unroll] for (uint m = 0; m < 4; ++m)
                tiles[Header + cells + (slot-First)*512 + m*128 + i] = pixels[m];
        }
    }
    if (i == 0) tiles[cell] = slot;
}

// Only a fully identical surface can be omitted. The CPU reads one word.
// Also used to verify a repeat before retrying a capture slot.
[numthreads(16,16,1)]
void Equal(uint3 pos : SV_DispatchThreadID, uint i : SV_GroupIndex)
{
    if (i == 0) changed = 0;
    GroupMemoryBarrierWithGroupSync();
    int3 coord = int3(pos.xy, 0);
    // Both textures have the same dimensions. Out-of-bounds Load returns 0.
    if (any(live.Load(coord) != prior.Load(coord))) InterlockedOr(changed, 1);
    GroupMemoryBarrierWithGroupSync();
    if (i == 0 && changed != 0) InterlockedOr(tiles[0], 1);
}
