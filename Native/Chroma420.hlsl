// Native-size NV12 from LAN Share's limited-range BT.709 H.264 path.
// A thread reconstructs a 2x2 cell. Keep the luma samples at their original
// locations and use the local luma/chroma relationship to recover text edges.
Texture2D<float> luma : register(t0);
Texture2D<float2> chroma : register(t1);
RWTexture2D<unorm float4> outputRGB : register(u0);

groupshared float3 cells[20*20];  // mean luma and the two centered chroma samples
groupshared float4 models[18*18]; // slopes and intercepts for both chroma planes

float4 Light(int2 p) {
    int3 a = int3(2*p, 0);
    return (float4(luma.Load(a), luma.Load(a+int3(1,0,0)),
                   luma.Load(a+int3(0,1,0)), luma.Load(a+int3(1,1,0))) * 255 - 16) / 219;
}

[numthreads(16,16,1)]
void main(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID, uint lane : SV_GroupIndex) {
    uint w, h;
    chroma.GetDimensions(w, h);
    int2 origin = int2(group.xy) * 16;
    // Include the ring needed for interpolation and the one for the local fit.
    for (uint i = lane; i < 400u; i += 256u) {
        int2 p = clamp(origin + int2(i%20, i/20) - 2, 0, int2(w,h)-1);
        float2 uv = (chroma.Load(int3(p,0)) * 255 - 128) / 224;
        cells[i] = float3(dot(Light(p), 0.25), uv);
    }
    GroupMemoryBarrierWithGroupSync();
    for (uint j = lane; j < 324u; j += 256u) {
        int k = j%18 + 20*(j/18);
        float3 mean = 0, product = 0;
        [unroll] for (int v = 0; v < 3; v++)
            [unroll] for (int u = 0; u < 3; u++) {
                float3 value = cells[k+20*v+u];
                mean += value;
                product += value.x * value;
            }
        mean /= 9;
        float3 cov = product/9 - mean.x * mean;
        // Regularize low-contrast neighborhoods and bound color extrapolation.
        float2 slope = clamp(cov.yz / (cov.x + 0.0025), -1, 1);
        models[j] = float4(slope, cells[k+21].yz - slope * cells[k+21].x);
    }
    GroupMemoryBarrierWithGroupSync();
    int2 cell = origin + int2(thread.xy);
    if (cell.x >= int(w) || cell.y >= int(h)) return;
    int at = 19 + thread.x + 18*thread.y;
    float4 y = Light(cell);
    float2 uv[4], sum = 0;
    [unroll] for (int n = 0; n < 4; ++n) {
        int x = (n&1) ? 1 : -1, row = n < 2 ? -18 : 18;
        float4 model = (9*models[at] + 3*(models[at+x] + models[at+row]) + models[at+x+row])/16;
        uv[n] = model.xy*y[n] + model.zw;
        sum += uv[n];
    }
    // Restore most of the cell's original chroma average without introducing
    // a hard boundary between adjacent cells in smooth gradients.
    float2 correction = 0.65 * (cells[42+thread.x+20*thread.y].yz - sum/4);
    [unroll] for (int m = 0; m < 4; ++m) {
        float2 c = uv[m] + correction;
        float3 rgb = y[m] + float3(1.5748*c.y, -0.187324*c.x - 0.468124*c.y, 1.8556*c.x);
        outputRGB[2*cell + int2(m&1,m/2)] = float4(saturate(rgb), 1);
    }
}
