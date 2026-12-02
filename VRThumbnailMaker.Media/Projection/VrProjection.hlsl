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
    float stereoLayout;
    float inputProjection;
    float outputProjection;
    float sourceHalfHorizontal;
    float sourceHalfVertical;
    float outputHalfHorizontal;
    float outputHalfVertical;
    float paniniDistance;
    float verticalCompression;
    float lensCenterX;
    float lensCenterY;
    float lensRadius;
    float4 sourceMask;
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

float3 OutputRay(float2 p, float3 legacy)
{
    if (outputProjection < 0.5) return legacy;
    float longitude = p.x * outputHalfHorizontal;
    if (outputProjection < 1.5)
        return normalize(float3(p * tan(float2(outputHalfHorizontal, outputHalfVertical)), 1));
    if (outputProjection < 2.5)
        return normalize(float3(sin(longitude), p.y * tan(outputHalfVertical), cos(longitude)));
    if (outputProjection < 3.5)
    {
        // General Panini: x = (d+1) sin(lon)/(d+cos(lon)).
        float d = paniniDistance;
        float x = p.x * sin(outputHalfHorizontal) / (d + cos(outputHalfHorizontal));
        longitude = atan(x) + asin(clamp(d * x / sqrt(1 + x * x), -1, 1));
        float scale = (d + 1) / (d + cos(longitude));
        float altitude = p.y * tan(outputHalfVertical) / lerp(scale, 1, verticalCompression);
        return normalize(float3(sin(longitude), altitude, cos(longitude)));
    }
    float latitude = p.y * outputHalfVertical;
    return float3(cos(latitude) * sin(longitude), sin(latitude), cos(latitude) * cos(longitude));
}

float FisheyeRadius(float angle)
{
    if (inputProjection < 4.5) return angle;
    if (inputProjection < 5.5) return sin(angle / 2);
    if (inputProjection < 6.5) return tan(angle / 2);
    return sin(angle);
}

float2 CubeUv(float3 p, float2 size)
{
    float3 a = abs(p);
    bool eac = inputProjection > 8.5;
    float2 faceUv, tile;
    if (a.z >= max(a.x, a.y))
    {
        faceUv = float2(p.z > 0 ? p.x : -p.x, -p.y) / a.z;
        tile = eac ? float2(1, p.z > 0 ? 0 : 1) : float2(p.z > 0 ? 1 : 2, 1);
        if (eac && p.z < 0) faceUv = faceUv.yx;
    }
    else if (a.x >= a.y)
    {
        faceUv = float2(p.x > 0 ? -p.z : p.z, -p.y) / a.x;
        tile = float2(eac ? (p.x > 0 ? 2 : 0) : (p.x > 0 ? 0 : 1), 0);
    }
    else
    {
        faceUv = float2(p.x, p.y > 0 ? p.z : -p.z) / a.y;
        tile = float2(p.y > 0 ? 2 : 0, !eac && p.y > 0 ? 0 : 1);
        if (eac) faceUv = float2(faceUv.y, -faceUv.x);
    }
    if (eac)
    {
        float2 pad = 2 / max(size, 9);
        faceUv = 0.5 + atan(faceUv) * 0.63661977236;
        return float2((faceUv.x + tile.x) * (1 - 2 * pad.x) / 3 + pad.x,
                      faceUv.y * (0.5 - 2 * pad.y) + pad.y + tile.y * 0.5);
    }
    float2 tiles = float2(3, 2);
    float2 inset = min(0.49, 0.5 * tiles / size);
    return (tile + clamp(0.5 + faceUv * 0.5, inset, 1 - inset)) / tiles;
}

bool MapInput(float3 direction, float2 size, out float2 uv)
{
    uv = 0.5;
    if (inputProjection > 7.5)
    {
        uv = CubeUv(direction, size);
    }
    else if (inputProjection < 1.5)
    {
        if (direction.z <= 0) return false;
        uv += direction.xy * float2(1, -1) / (2 * direction.z * tan(float2(sourceHalfHorizontal, sourceHalfVertical)));
    }
    else if (inputProjection < 3.5)
    {
        float longitude = atan2(direction.x, direction.z);
        float latitude = asin(clamp(direction.y, -1, 1));
        if (inputProjection > 2.5)
            uv += float2(longitude / sourceHalfHorizontal, -tan(latitude) / tan(sourceHalfVertical)) * 0.5;
        else uv += float2(longitude / sourceHalfHorizontal, -latitude / sourceHalfVertical) * 0.5;
    }
    else
    {
        float theta = acos(clamp(direction.z, -1, 1));
        float magnitude = length(direction.xy);
        if (magnitude <= 0.000001 && direction.z < 0) return false;
        float2 axis = magnitude > 0.000001 ? direction.xy * float2(1, -1) / magnitude : 0;
        float2 radial = FisheyeRadius(theta) * axis / float2(FisheyeRadius(sourceHalfHorizontal), FisheyeRadius(sourceHalfVertical));
        if (length(radial) > 1.000001 || (inputProjection > 6.5 && direction.z < 0)) return false;
        uv = float2(lensCenterX, lensCenterY) + radial * lensRadius;
    }
    return all(uv >= sourceMask.xy) && all(uv <= 1 - sourceMask.zw);
}

float4 PixelMain(Vertex vertex) : SV_Target
{
    float2 uv = vertex.uv;
    uint width, height;
    sourceImage.GetDimensions(width, height);
    float2 dimensions = float2(width, height);
    float2 start = 0;
    float2 end = dimensions;
    if (eye > 0.5 && stereoLayout != 1 && (stereoLayout == 2 ? height : width) > 1)
    {
        if (stereoLayout == 2)
        {
            float split = floor(height / 2.0);
            if (eye < 1.5) end.y = split; else start.y = split;
        }
        else
        {
            float split = floor(width / 2.0);
            if (eye < 1.5) end.x = split; else start.x = split;
        }
    }
    if ((projection > 0.5 || inputProjection > 0.5) && outputProjection < 4.5)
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
        direction = OutputRay(outputProjection > 0.5 ? MagnifyCenter((uv - 0.5) * float2(2, -2)) : centered, direction);
        float sr, cr, sp, cp, sy, cy;
        sincos(roll, sr, cr);
        sincos(pitch, sp, cp);
        sincos(yaw, sy, cy);
        direction = float3(direction.x * cr - direction.y * sr, direction.x * sr + direction.y * cr, direction.z);
        direction = float3(direction.x, direction.y * cp + direction.z * sp, direction.z * cp - direction.y * sp);
        direction = float3(direction.x * cy + direction.z * sy, direction.y, direction.z * cy - direction.x * sy);

        if (inputProjection > 0.5)
        {
            if (!MapInput(direction, end - start, uv)) return float4(0, 0, 0, 1);
        }
        else if (direction.z < 0) return float4(0, 0, 0, 1);
        else if (projection < 1.5)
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
        float sourceAspect = (end.x - start.x) / (end.y - start.y);
        float scaledAspect = sourceAspect * inverseAspect;
        float2 scale = float2(min(1.0, scaledAspect), min(1.0, 1.0 / scaledAspect));
        uv = 0.5 + (uv - 0.5) / scale;
        if (any(uv < 0) || any(uv > 1)) return float4(0, 0, 0, 1);
        if (centerStrength > 0 && outputProjection < 4.5) uv = 0.5 + 0.5 * MagnifyCenter(uv * 2 - 1);
    }

    if (eye > 0.5)
    {
        uv = clamp(lerp(start, end, uv), start + 0.5, end - 0.5) / dimensions;
    }
    float4 source = sourceImage.Sample(bilinearClamp, uv);
    if (yuvInput < 0.5) return source;

    float y = (source.r - yOffset) * yScale;
    float2 chromaUv = uv;
    if (eye > 0.5)
    {
        uint chromaWidth, chromaHeight;
        chromaImage.GetDimensions(chromaWidth, chromaHeight);
        float2 halfTexel = 0.5 / float2(chromaWidth, chromaHeight);
        float2 minimum = start / dimensions + halfTexel;
        float2 maximum = end / dimensions - halfTexel;
        chromaUv = clamp(uv, min(minimum, maximum), max(minimum, maximum));
    }
    float2 cbcr = (chromaImage.Sample(bilinearClamp, chromaUv).rg - cOffset) * cScale;
    float red = y + 2 * (1 - coefficientR) * cbcr.y;
    float blue = y + 2 * (1 - coefficientB) * cbcr.x;
    float green = (y - coefficientR * red - coefficientB * blue) / (1 - coefficientR - coefficientB);
    return float4(saturate(float3(red, green, blue)), 1);
}
