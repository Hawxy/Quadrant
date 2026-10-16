// BGRA8 to NV12 in limited-range BT.709. The 8-bit RGB values are taken as BT.709 non-linear R'G'B', and chroma is the
// average of each 2x2 block. One thread converts one 2x2 block: four luma samples and one chroma pair.

#define RS "RootConstants(num32BitConstants = 2, b0), DescriptorTable(SRV(t0)), DescriptorTable(UAV(u0, numDescriptors = 2))"

cbuffer Constants : register(b0)
{
    uint2 Size; // width and height in pixels, both even
};

Texture2D<float4> Source : register(t0);
RWTexture2D<unorm float> Luma : register(u0);
RWTexture2D<unorm float2> Chroma : register(u1);

static const float3 LumaWeights = float3(0.2126, 0.7152, 0.0722);
static const float3 CbWeights = float3(-0.114572, -0.385428, 0.5);
static const float3 CrWeights = float3(0.5, -0.454153, -0.045847);

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint2 block = id.xy * 2;
    if (any(block >= Size))
        return;

    float3 sum = 0;
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        uint2 pixel = block + uint2(i & 1, i >> 1);
        float3 rgb = Source[pixel].rgb;
        Luma[pixel] = (16.0 + 219.0 * dot(rgb, LumaWeights)) / 255.0;
        sum += rgb;
    }

    float3 average = sum * 0.25;
    Chroma[id.xy] = float2(128.0 + 224.0 * dot(average, CbWeights), 128.0 + 224.0 * dot(average, CrWeights)) / 255.0;
}
