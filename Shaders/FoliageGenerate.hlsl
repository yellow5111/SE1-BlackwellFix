// Runs the game's own Foliage/FoliageStreaming.hlsl generation per voxel triangle. The include
// handler rewrites its geometry shader into a plain function that appends into PointSink.
#define USE_VOXEL_DATA
#include <Foliage/Foliage.hlsli>
#include <VertexTransformations.hlsli>

Buffer<uint4> VoxelPositions : register(t0);
Buffer<uint2> VoxelNormals : register(t1);
Buffer<uint> VoxelIndices : register(t2);

RWStructuredBuffer<FoliageStreamGeometryOutputVertex> Points : register(u0);
RWByteAddressBuffer DrawArgs : register(u1);

struct PointSink
{
    uint unused;

    void Append(FoliageStreamGeometryOutputVertex v)
    {
        uint index, capacity, stride;
        DrawArgs.InterlockedAdd(4, 1, index);
        Points.GetDimensions(capacity, stride);
        if (index < capacity)
            Points[index] = v;
    }

    void RestartStrip()
    {
    }
};

#include <Foliage/FoliageStreaming.hlsl>

// Same result as the voxel FOLIAGE_STREAMING_PASS vertex shader (VertexTemplateBase, USE_VOXEL_DATA, no morphing).
FoliageStreamVertex LoadVertex(uint index)
{
    uint4 position = VoxelPositions[index];
    uint normal = VoxelNormals[index].x;
    FoliageStreamVertex v;
    v.position = asfloat(position.xyz) * object_.voxel_scale + object_.voxel_offset;
    v.normal = normalize(mul(unpack_normal(uint2(normal & 0xFFFF, normal >> 16)), (float3x3)get_object_matrix()));
    v.material_weights = unpack_voxel_weights(asint(position.w) >> 24);
    return v;
}

[numthreads(64, 1, 1)]
void __compute_shader(uint3 id : SV_DispatchThreadID)
{
    FoliageStreamVertex input[3];
    [unroll]
    for (uint i = 0; i < 3; i++)
        input[i] = LoadVertex(VoxelIndices[id.x * 3 + i]);

    PointSink sink;
    sink.unused = 0;
    __geometry_shader(input, id.x, sink);
}
