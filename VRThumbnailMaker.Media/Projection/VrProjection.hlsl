Texture2D sourceImage : register(t0);
Texture2D chromaImage : register(t1);
SamplerState bilinearClamp : register(s0);

cbuffer Transform : register(b0)
{
    float tanHalfHorizontalFov;
    float inverseAspect;
    float yaw;
    float pitch;
    float roll;
    float eye;
    float projection;
    float wideHalfAngle;
    float yuvInput;
    float yOffset;
    float cOffset;
    float yScale;
    float cScale;
    float coefficientR;
    float coefficientB;
    float centerStrength;
    float edgeStrength;
    float radialEdgeCorrection;
};

struct Vertex
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

Vertex VertexMain(uint id : SV_VertexID)
{
    Vertex result;
    result.uv = float2((id << 1) & 2, id & 2);
    result.position = float4(result.uv.x * 2 - 1, 1 - result.uv.y * 2, 0, 1);
    return result;
}

float2 MagnifyCenter(float2 centered)
{
    if (centerStrength <= 0) return centered;
    // Keep all four edges fixed, matching the source viewport outline.
    float2 edgeWeight = saturate(1 - centered * centered);
    return centered / (1 + centerStrength * edgeWeight.x * edgeWeight.y);
}

float4 PixelMain(Vertex vertex) : SV_Target
{
    float2 uv = vertex.uv;
    uint width, height;
    sourceImage.GetDimensions(width, height);
    float split = floor(width / 2.0);
    float start = eye < 1.5 ? 0 : split;
    float end = eye > 0.5 && eye < 1.5 ? split : width;
    if (projection > 0.5)
    {
        float2 centered = MagnifyCenter((uv - float2(0.5, 0.5)) * float2(2, -2));
        float tanQuarterFov = 0;
        if (edgeStrength > 0 && (wideHalfAngle <= 0 || radialEdgeCorrection > 0.5))
            tanQuarterFov = tanHalfHorizontalFov / (sqrt(1 + tanHalfHorizontalFov * tanHalfHorizontalFov) + 1);
        if (edgeStrength > 0 && radialEdgeCorrection > 0.5)
        {
            // This smooth radius is one along the entire rectangular perimeter.
            float2 squared = centered * centered;
            float radiusSquared = saturate(squared.x + squared.y - squared.x * squared.y);
            float angularScale = (1 - tanQuarterFov * tanQuarterFov) /
                (1 - radiusSquared * tanQuarterFov * tanQuarterFov);
            centered *= lerp(1, angularScale, edgeStrength);
        }
        float3 direction = normalize(float3(centered * float2(1, inverseAspect) * tanHalfHorizontalFov, 1));
        if (edgeStrength > 0 && radialEdgeCorrection <= 0.5 && wideHalfAngle <= 0)
        {
            // Inverse horizontal Panini (d=1), normalized to keep both FOV boundaries.
            // Keep the vertical tangent coordinate to avoid changing the sampled footprint.
            float u = centered.x * tanQuarterFov;
            float x = lerp(centered.x * tanHalfHorizontalFov, 2 * u / (1 - u * u), edgeStrength);
            direction = normalize(float3(x, centered.y * inverseAspect * tanHalfHorizontalFov, 1));
        }
        else if (wideHalfAngle > 0)
        {
            float longitude = centered.x * wideHalfAngle;
            if (edgeStrength > 0 && radialEdgeCorrection <= 0.5)
                longitude = lerp(longitude, 2 * atan(centered.x * tan(wideHalfAngle / 2)), edgeStrength);
            direction = normalize(float3(sin(longitude), centered.y * inverseAspect * tanHalfHorizontalFov, cos(longitude)));
        }
        float sr, cr, sp, cp, sy, cy;
        sincos(roll, sr, cr);
        sincos(pitch, sp, cp);
        sincos(yaw, sy, cy);
        direction = float3(direction.x * cr - direction.y * sr, direction.x * sr + direction.y * cr, direction.z);
        direction = float3(direction.x, direction.y * cp + direction.z * sp, direction.z * cp - direction.y * sp);
        direction = float3(direction.x * cy + direction.z * sy, direction.y, direction.z * cy - direction.x * sy);

        if (direction.z < 0) return float4(0, 0, 0, 1);
        if (projection < 1.5)
        {
            uv = float2(0.5 + atan2(direction.x, direction.z) / 3.14159265359,
                0.5 - asin(clamp(direction.y, -1, 1)) / 3.14159265359);
        }
        else
        {
            float radius = acos(clamp(direction.z, 0, 1)) / 3.14159265359;
            float xy = length(direction.xy);
            float2 radial = xy > 0.000001 ? direction.xy / xy : float2(0, 0);
            uv = float2(0.5, 0.5) + radius * float2(radial.x, -radial.y);
        }
    }
    else
    {
        float sourceAspect = (end - start) / height;
        float scaledAspect = sourceAspect * inverseAspect;
        float2 scale = float2(min(1.0, scaledAspect), min(1.0, 1.0 / scaledAspect));
        uv = 0.5 + (uv - 0.5) / scale;
        if (any(uv < 0) || any(uv > 1)) return float4(0, 0, 0, 1);
        if (centerStrength > 0) uv = 0.5 + 0.5 * MagnifyCenter(uv * 2 - 1);
    }

    if (eye > 0.5)
    {
        uv.x = clamp(lerp(start, end, uv.x), start + 0.5, end - 0.5) / width;
    }
    float4 source = sourceImage.Sample(bilinearClamp, uv);
    if (yuvInput < 0.5) return source;

    float y = (source.r - yOffset) * yScale;
    float2 chromaUv = uv;
    if (eye > 0.5)
    {
        uint chromaWidth, chromaHeight;
        chromaImage.GetDimensions(chromaWidth, chromaHeight);
        float halfTexel = 0.5 / chromaWidth;
        float minimum = start / width + halfTexel;
        float maximum = end / width - halfTexel;
        chromaUv.x = minimum < maximum ? clamp(uv.x, minimum, maximum) : (start + end) / (2 * width);
    }
    float2 cbcr = (chromaImage.Sample(bilinearClamp, chromaUv).rg - cOffset) * cScale;
    float red = y + 2 * (1 - coefficientR) * cbcr.y;
    float blue = y + 2 * (1 - coefficientB) * cbcr.x;
    float green = (y - coefficientR * red - coefficientB * blue) / (1 - coefficientR - coefficientB);
    return float4(saturate(float3(red, green, blue)), 1);
}
