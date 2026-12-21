// Canonical HLSL source for the native WinUI 3 D3D11 immersive flowing backdrop.
// Recompile offline into ImmersiveBackdropShaders.cs with Windows SDK fxc.exe:
//   fxc /O3 /Qstrip_debug /Qstrip_reflect /Qstrip_priv /T vs_4_0 /E VSMain /Fo vs.cso ImmersiveBackdrop.hlsl
//   fxc /O3 /Qstrip_debug /Qstrip_reflect /Qstrip_priv /T ps_4_0 /E PSMain /Fo ps.cso ImmersiveBackdrop.hlsl

cbuffer LayerParams : register(b0) {
    float2 u_resolution;
    float u_alpha;
    float u_seed;
    float2 u_center;
    float u_reach;
    float u_breath;
    float u_sine;
    float u_cosine;
    float u_swellX;
    float u_swellY;
    float u_rippleX;
    float u_rippleY;
    float u_mix;
    float u_pad;
};

struct VSIn {
    float2 uv : TEXCOORD0;
};

struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

PSIn VSMain(VSIn input) {
    const float PI = 3.14159265359;
    float u = input.uv.x * 2.0 - 1.0;
    float v = input.uv.y * 2.0 - 1.0;
    float x = u * u_breath
        + 0.075 * sin(PI * (0.9 * v + 0.6 * u) + u_swellX)
        + 0.035 * sin(PI * (1.7 * v - 0.4 * u) + u_rippleX);
    float y = v * u_breath
        + 0.075 * cos(PI * (0.8 * u - 0.5 * v) + u_swellY)
        + 0.035 * sin(PI * (1.5 * u + 0.7 * v) + u_rippleY);
    float2 px = u_center + float2(x * u_cosine - y * u_sine, x * u_sine + y * u_cosine) * u_reach;
    float2 clip = px / u_resolution * 2.0 - 1.0;
    PSIn o;
    o.pos = float4(clip.x, -clip.y, 0.0, 1.0);
    o.uv = input.uv;
    return o;
}

Texture2D u_fieldFrom : register(t0);
Texture2D u_fieldTo : register(t1);
SamplerState u_sampler : register(s0);

float noise(float2 pixel) {
    return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
}

float4 PSMain(PSIn input) : SV_TARGET {
    float2 pixel = input.pos.xy + u_seed;
    float grain = noise(pixel) + noise(pixel + float2(19.19, 47.77)) - 1.0;
    float3 fromRgb = u_fieldFrom.Sample(u_sampler, input.uv).rgb;
    float3 toRgb = u_fieldTo.Sample(u_sampler, input.uv).rgb;
    float3 rgb = lerp(fromRgb, toRgb, u_mix) + grain * (1.5 / 255.0);
    return float4(rgb, u_alpha);
}
