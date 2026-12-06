// Runs the game's own Foliage/Foliage.hlsl geometry shader once per output vertex. The include
// handler rewrites it into a plain function; VertexPicker keeps only the strip vertex this
// invocation needs. Compiled twice, with and without ROCK_FOLIAGE, like the vanilla pass.
#include <Foliage/Foliage.hlsli>

static uint g_target;
static uint g_count;
static RenderingPixelInput g_vertex;

struct VertexPicker
{
    uint unused;

    void Append(RenderingPixelInput v)
    {
        if (g_count == g_target)
            g_vertex = v;
        g_count++;
    }

    void RestartStrip()
    {
    }
};

#include <Foliage/Foliage.hlsl>

StructuredBuffer<FoliageStreamGeometryOutputVertex> FoliagePoints : register(t2);

void __foliage_vertex_shader(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID, out RenderingPixelInput output)
{
    output = (RenderingPixelInput)0;

    uint capacity, stride;
    FoliagePoints.GetDimensions(capacity, stride);
    if (instanceId >= capacity)
        return;

    // Triangle list from the strip: odd triangles swap their first two corners to keep the winding.
    uint strip = vertexId / 3;
    uint corner = vertexId % 3;
    if ((strip & 1) && corner < 2)
        corner = 1 - corner;
    g_target = strip + corner;
    g_count = 0;

    // Same as the vanilla __vertex_shader, decoding the packed bytes as integers.
    FoliageStreamGeometryOutputVertex p = FoliagePoints[instanceId];
    uint4 bytes = (p.NormalSeedMaterialId >> uint4(0, 8, 16, 24)) & 0xFF;
    RenderingVertexOutput points[1];
    // The geometry shader skips points whose position.w is 0.
    points[0].position = float4(mul(float4(p.position, 1), get_object_matrix()).xyz, 1);
    points[0].position.w = 1;
    points[0].InstancePosition = float4(p.position, 1);
    points[0].normal = normalize(UnpackNormal(bytes.xy / 255.0f));
    points[0].IdSeed = bytes.z * 256 + bytes.w;

    VertexPicker picker;
    picker.unused = 0;
    __geometry_shader(points, picker);

    if (strip + 2 < g_count)
        output = g_vertex;
}
