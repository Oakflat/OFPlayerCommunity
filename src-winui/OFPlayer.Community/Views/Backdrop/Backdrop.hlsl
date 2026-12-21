Texture2D currentImage : register(t0);
Texture2D previousImage : register(t1);
SamplerState linearClamp : register(s0);

cbuffer DrawParameters : register(b0)
{
    float2 currentScale;
    float2 previousScale;
    float cornerRadius;
    float transition;
    float darkMode;
    float opaque;
    float2 blurStep;
    float tint;
    float luminanceCap;
    float4 matte;
    float dither;
    float overlay;
    float2 padding;
};

struct Vertex
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

Vertex Fullscreen(uint id : SV_VertexID)
{
    Vertex result;
    result.uv = float2((id << 1) & 2, id & 2);
    result.position = float4(result.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return result;
}

float4 Downsample(Vertex input) : SV_Target
{
    float2 uv = input.uv;
    float2 d = blurStep;
    return currentImage.Sample(linearClamp, uv) * 0.5
        + (currentImage.Sample(linearClamp, uv + float2(-d.x, -d.y))
         + currentImage.Sample(linearClamp, uv + float2( d.x, -d.y))
         + currentImage.Sample(linearClamp, uv + float2(-d.x,  d.y))
         + currentImage.Sample(linearClamp, uv + float2( d.x,  d.y))) * 0.125;
}

float4 Blur(Vertex input) : SV_Target
{
    float2 uv = input.uv;
    return currentImage.Sample(linearClamp, uv) * 0.227027
        + (currentImage.Sample(linearClamp, uv + blurStep * 1.384615)
         + currentImage.Sample(linearClamp, uv - blurStep * 1.384615)) * 0.316216
        + (currentImage.Sample(linearClamp, uv + blurStep * 3.230769)
         + currentImage.Sample(linearClamp, uv - blurStep * 3.230769)) * 0.070270;
}

float4 SamplePlaced(Texture2D image, float2 uv, float2 scale)
{
    uv = (uv - 0.5) * scale + 0.5;
    if (any(uv < 0) || any(uv > 1)) return matte;
    return image.Sample(linearClamp, uv);
}

float3 DarkTone(float3 rgb)
{
    const float3 weights = float3(0.2126, 0.7152, 0.0722);
    const float knee = 64.0 / 255.0;
    float gray = dot(rgb, weights);
    rgb = saturate(lerp(gray.xxx, rgb, 1.15)) * 0.52;
    float luminance = dot(rgb, weights);
    return luminance <= knee ? rgb : rgb * ((knee + (luminance - knee) * 0.24) / luminance);
}

float Noise(float2 position)
{
    return frac(52.9829189 * frac(dot(position, float2(0.06711056, 0.00583715))));
}

float4 Composite(Vertex input) : SV_Target
{
    float4 color = SamplePlaced(currentImage, input.uv, currentScale);
    if (darkMode > 0.5) color = float4(DarkTone(color.rgb), 1);
    if (overlay > 0.5)
    {
        float2 uv = (input.uv - 0.5) * currentScale + 0.5;
        float4 subtitle = any(uv < 0) || any(uv > 1) ? 0 : previousImage.Sample(linearClamp, uv);
        color.rgb = subtitle.rgb + color.rgb * (1 - subtitle.a);
    }
    else if (transition < 1)
    {
        float4 previous = SamplePlaced(previousImage, input.uv, previousScale);
        if (darkMode > 0.5) previous = float4(DarkTone(previous.rgb), 1);
        color = lerp(previous, color, transition);
    }
    if (tint > 0)
    {
        const float3 weights = float3(0.299, 0.587, 0.114);
        float gray = dot(color.rgb, weights);
        color.rgb = lerp(lerp(gray.xxx, color.rgb, 1.22), float3(22, 22, 27) / 255.0, tint);
        float luminance = dot(color.rgb, weights);
        if (luminance > luminanceCap) color.rgb *= luminanceCap / luminance;
    }
    color.a = lerp(color.a, 1, opaque);
    if (dither > 0)
    {
        float2 p = floor(input.position.xy);
        float triangular = Noise(p) + Noise(p.yx + float2(19, 71)) - 1;
        color.rgb = clamp(color.rgb + (triangular * dither / 255.0) * color.a, 0, color.a);
    }
    if (cornerRadius > 0 && all(input.position.xy < cornerRadius))
    {
        float distance = length(input.position.xy - cornerRadius) - cornerRadius;
        color *= saturate(0.5 - distance);
    }
    return color;
}
