// Capsule distance, two-zone displacement and quarter-round bevel adapted from
// alphamerics/liquid-glass, src/surface/liquid_composition.hlsl, fe28a1ce90c9.
// The upstream MIT notice is in licenses/alphamerics-liquid-glass-MIT.txt.
sampler2D desktop : register(s0);
float4 lens : register(c0); // surface width/height ratio, reciprocal texture width/height, corner radius / height

float roundedBoxSd(float2 position, float2 halfExtents, float radius)
{
    const float2 q = abs(position) - (halfExtents - radius);
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - radius;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = (uv - 0.5) * float2(lens.x, 1);
    float2 halfExtents = float2(lens.x, 1) * 0.5;
    float corner = lens.w;
    float2 straight = halfExtents - corner;
    float2 radial = p - clamp(p, -straight, straight);
    float radius = length(radial);
    float depth = -roundedBoxSd(p, halfExtents, corner);
    float2 normal = radial / max(radius, 0.001);
    float panel = corner < 0.48 ? 1 : 0;
    float bevel = pow(saturate(1 - depth * lerp(6.2, 24.0, panel)), 2.2);
    float2 texel = lens.yz;
    float2 edgeBend = normal * bevel * texel * float2(30, 17);
    float lensProfile = 1.0 - bevel;
    float2 bend = edgeBend - (uv - 0.5) * lerp(0.085, 0.019, panel) * lensProfile;
    float2 center = uv - bend;
    float3 blur = tex2D(desktop, center).rgb * 0.28;
    blur += tex2D(desktop, center + texel * float2(-5, -3)).rgb * 0.18;
    blur += tex2D(desktop, center + texel * float2( 5, -3)).rgb * 0.18;
    blur += tex2D(desktop, center + texel * float2(-5,  3)).rgb * 0.18;
    blur += tex2D(desktop, center + texel * float2( 5,  3)).rgb * 0.18;
    float fresnel = exp2(-max(depth, 0) * 62);
    float lower = smoothstep(0.07, 1.0, uv.y);
    float bevelU = saturate(depth * 39);
    float3 bevelNormal = float3(normal * (1.0 - bevelU), sqrt(max(2.0 * bevelU - bevelU * bevelU, 0.0)));
    float glint = pow(saturate(dot(bevelNormal, float3(-0.22, 0.86, 0.46))), 9.0);
    float specular = fresnel * (0.08 + max(normal.y, 0) * 0.075) + glint * (1 - bevelU) * 0.27;
    // WPF supplies display-encoded BGR32 pixels. Apply identical transfer to each
    // channel, then combine the refracted image with neutral absorption and light.
    float3 linearBackdrop = pow(saturate(blur), 2.2);
    float transmission = lerp(lerp(0.025, 0.19, lower), lerp(0.018, 0.055, lower), panel);
    float shading = lerp(0.0025, 0.012, lower);
    float3 color = pow(saturate(linearBackdrop * transmission + shading + specular * 0.29), 1.0 / 2.2);
    float alpha = saturate(0.5 + depth / max(texel.y, 0.0001));
    return float4(saturate(color) * alpha, alpha);
}
