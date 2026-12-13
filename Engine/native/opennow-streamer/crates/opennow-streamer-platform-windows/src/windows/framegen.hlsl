Texture2D<float4> Latest : register(t0);
Texture2D<float4> Previous : register(t1);
SamplerState Linear : register(s0);

cbuffer FrameGenConstants : register(b0)
{
    float2 Texel;
    float Extrapolation;
    float Sharpness;
};

struct VertexOut
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

VertexOut vertex_main(uint id : SV_VertexID)
{
    VertexOut output;
    float2 corner = float2((id << 1) & 2, id & 2);
    output.uv = corner;
    output.position = float4(corner.x * 2.0 - 1.0, 1.0 - corner.y * 2.0, 0.0, 1.0);
    return output;
}

float luma(float3 rgb)
{
    return dot(rgb, float3(0.2126, 0.7152, 0.0722));
}

float4 pixel_main(VertexOut input) : SV_Target
{
    float2 uv = input.uv;
    float3 current = Latest.SampleLevel(Linear, uv, 0).rgb;
    if (Extrapolation == 0 && Sharpness == 0)
        return float4(current, 1);

    float2 dx = float2(Texel.x, 0);
    float2 dy = float2(0, Texel.y);
    float3 left = Latest.SampleLevel(Linear, uv - dx, 0).rgb;
    float3 right = Latest.SampleLevel(Linear, uv + dx, 0).rgb;
    float3 top = Latest.SampleLevel(Linear, uv - dy, 0).rgb;
    float3 bottom = Latest.SampleLevel(Linear, uv + dy, 0).rgb;
    float3 color = current;
    if (Extrapolation > 0)
    {
        // Estimate small edge motion along the brightness gradient. Trust it
        // only if the displaced previous sample is a better color match.
        float3 previous = Previous.SampleLevel(Linear, uv, 0).rgb;
        float2 gradient = 0.5 * float2(luma(right - left), luma(bottom - top));
        float2 offset = gradient * luma(current - previous) / (dot(gradient, gradient) + 0.001);
        offset = clamp(offset, -2.0, 2.0) * Texel;
        float3 matchColor = Previous.SampleLevel(Linear, uv + offset, 0).rgb;
        float error = luma(abs(current - matchColor));
        float change = luma(abs(current - previous));
        float trust = saturate((change - error) / (change + 0.008))
                    * (1 - smoothstep(0.06, 0.22, change));
        color = Latest.SampleLevel(Linear, uv + offset * Extrapolation * trust, 0).rgb;
    }
    float3 detail = current - (left + right + top + bottom) * 0.25;
    color += clamp(Sharpness * detail, -0.035, 0.035);
    return float4(saturate(color), 1.0);
}
