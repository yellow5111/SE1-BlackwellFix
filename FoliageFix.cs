using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using HarmonyLib;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRage.Utils;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;

namespace SE1.BlackwellFix
{
    // Replaces the grass geometry-shader stream-output + DrawAuto path (device removed on RTX 50 drivers)
    // with compute-shader generation and DrawInstancedIndirect. Vanilla still does all CPU-side work,
    // constant buffers and pipeline state; only its SO bind, SO draw and DrawAuto are swapped out.
    internal static class FoliageFix
    {
        internal static Action<string> Log = message => MyLog.Default.WriteLine("[SE1.BlackwellFix] " + message);

        private const int GrassVerticesPerInstance = 6;
        private const int RockVerticesPerInstance = 33;
        private static readonly int[] GrassArgs = { GrassVerticesPerInstance, 0, 0, 0 };
        private static readonly int[] RockArgs = { RockVerticesPerInstance, 0, 0, 0 };

        private static MethodInfo s_genRecordCommands, s_renderRecordCommands, s_disposeFoliageBuffer;
        private static MethodInfo s_setTarget, s_drawIndexed, s_drawAuto;
        private static Func<object, DeviceContext> s_deviceContext;
        private static Func<object, int> s_elementCount;
        private static FieldInfo s_materialTable, s_materialFoliage, s_boxedValue, s_foliageType;

        private static byte[] s_generateCode, s_grassCode, s_rockCode;
        private static Device s_device;
        private static ComputeShader s_generate;
        private static VertexShader s_grassVs, s_rockVs;
        private static readonly Mirror s_positions = new Mirror(), s_normals = new Mirror(), s_indices = new Mirror();
        private static readonly ConditionalWeakTable<object, Instances> s_instances = new ConditionalWeakTable<object, Instances>();
        private static volatile bool s_failed;

        [ThreadStatic] private static int t_voxelMatId;
        [ThreadStatic] private static object t_stream;

        internal static bool Apply(Harmony harmony, string shadersRoot)
        {
            try
            {
                if (!Resolve())
                    return false;

                s_generateCode = Compile(shadersRoot, "FoliageGenerate.hlsl", "__compute_shader", "cs_5_0");
                s_grassCode = Compile(shadersRoot, "FoliageRender.hlsl", "__foliage_vertex_shader", "vs_5_0");
                s_rockCode = Compile(shadersRoot, "FoliageRender.hlsl", "__foliage_vertex_shader", "vs_5_0", new ShaderMacro("ROCK_FOLIAGE", null));
                Log("Shaders compiled (generate " + s_generateCode.Length + " B, grass " + s_grassCode.Length + " B, rock " + s_rockCode.Length + " B)");
            }
            catch (Exception e)
            {
                Log("Startup failed, vanilla foliage left untouched: " + e);
                return false;
            }

            try
            {
                harmony.Patch(s_genRecordCommands, prefix: new HarmonyMethod(typeof(FoliageFix), nameof(GenPrefix)), transpiler: new HarmonyMethod(typeof(FoliageFix), nameof(GenTranspiler)));
                harmony.Patch(s_renderRecordCommands, prefix: new HarmonyMethod(typeof(FoliageFix), nameof(RenderPrefix)), transpiler: new HarmonyMethod(typeof(FoliageFix), nameof(RenderTranspiler)));
                harmony.Patch(s_disposeFoliageBuffer, postfix: new HarmonyMethod(typeof(FoliageFix), nameof(DisposeFoliageBufferPostfix)));
                harmony.Patch(AccessTools.Method(s_genRecordCommands.DeclaringType, "Consume"), postfix: new HarmonyMethod(typeof(FoliageFix), nameof(ReadProbes)));
            }
            catch (Exception e)
            {
                harmony.UnpatchAll(harmony.Id);
                Log("Patching failed, vanilla foliage left untouched: " + e);
                return false;
            }

            Log("Active: grass and rocks use compute generation + DrawInstancedIndirect, no stream-output or DrawAuto");
            return true;
        }

        private static bool Resolve()
        {
            var missing = new List<string>();
            int total = 0;
            T Need<T>(string name, Func<T> get) where T : class
            {
                total++;
                T value = null;
                string error = "";
                try { value = get(); } catch (Exception e) { error = " (" + e.GetType().Name + ": " + e.Message + ")"; }
                if (value == null)
                    missing.Add(name + error);
                return value;
            }

            Assembly render = Assembly.Load("VRage.Render11");
            Type genPass = Need("VRageRender.MyFoliageGeneratingPass", () => render.GetType("VRageRender.MyFoliageGeneratingPass"));
            Type renderPass = Need("VRageRender.MyFoliageRenderingPass", () => render.GetType("VRageRender.MyFoliageRenderingPass"));
            Type rc = Need("VRage.Render11.RenderContext.MyRenderContext", () => render.GetType("VRage.Render11.RenderContext.MyRenderContext"));
            Type buffer = Need("VRage.Render11.Resources.IBuffer", () => render.GetType("VRage.Render11.Resources.IBuffer"));
            Type vertexBuffer = Need("VRage.Render11.Resources.IVertexBuffer", () => render.GetType("VRage.Render11.Resources.IVertexBuffer"));

            s_genRecordCommands = Need("MyFoliageGeneratingPass.RecordCommands(proxy, stream, int voxelMatId, VertexShader, InputLayout)",
                () => FindRecordCommands(genPass, p => p.Length == 5 && p[2].Name == "voxelMatId" && p[2].ParameterType == typeof(int)
                    && p[3].ParameterType == typeof(VertexShader) && p[4].ParameterType == typeof(InputLayout)));
            s_renderRecordCommands = Need("MyFoliageRenderingPass.RecordCommands(proxy, ref cod, IVertexBuffer stream, int voxelMatId)",
                () => FindRecordCommands(renderPass, p => p.Length == 4 && p[2].Name == "stream" && p[2].ParameterType == vertexBuffer
                    && p[3].Name == "voxelMatId" && p[3].ParameterType == typeof(int)));
            s_setTarget = Need("MyRenderContext.SetTarget(IBuffer, int)", () => AccessTools.Method(rc, "SetTarget", new[] { buffer, typeof(int) }));
            s_drawIndexed = Need("MyRenderContext.DrawIndexed(int, int, int)", () => AccessTools.Method(rc, "DrawIndexed", new[] { typeof(int), typeof(int), typeof(int) }));
            s_drawAuto = Need("MyRenderContext.DrawAuto()", () => AccessTools.Method(rc, "DrawAuto", Type.EmptyTypes));
            s_deviceContext = Need("MyRenderContext.DeviceContext", () => Getter<DeviceContext>(rc, AccessTools.Property(rc, "DeviceContext")));
            s_elementCount = Need("IBuffer.ElementCount", () => Getter<int>(buffer, AccessTools.Property(buffer, "ElementCount")));
            Type materials = render.GetType("VRageRender.MyVoxelMaterials");
            s_materialTable = Need("MyVoxelMaterials.Table", () => AccessTools.Field(materials, "Table"));
            s_materialFoliage = Need("MyVoxelMaterial.Foliage", () => AccessTools.Field(s_materialTable.FieldType.GetElementType(), "Foliage"));
            s_boxedValue = Need("Boxed<MaterialFoliage>.BoxedValue", () => AccessTools.Field(s_materialFoliage.FieldType, "BoxedValue"));
            s_foliageType = Need("MaterialFoliage.Type", () => AccessTools.Field(s_boxedValue.FieldType, "Type") is FieldInfo f && f.FieldType.IsEnum ? f : null);
            s_disposeFoliageBuffer = Need("MyFoliageManager.FoliageBufferAllocator.Dispose(IVertexBuffer)",
                () => AccessTools.Method(render.GetType("VRage.Render11.Scene.Components.MyFoliageManager+FoliageBufferAllocator"), "Dispose", new[] { vertexBuffer }));
            Need("one SetTarget call in MyFoliageGeneratingPass.RecordCommands", () => CallCount(s_genRecordCommands, s_setTarget) == 1 ? "" : null);
            Need("one DrawIndexed call in MyFoliageGeneratingPass.RecordCommands", () => CallCount(s_genRecordCommands, s_drawIndexed) == 1 ? "" : null);
            Need("one DrawAuto call in MyFoliageRenderingPass.RecordCommands", () => CallCount(s_renderRecordCommands, s_drawAuto) == 1 ? "" : null);

            Log($"{total - missing.Count}/{total} reflection targets resolved");
            if (missing.Count == 0)
                return true;
            Log("Missing (game update?): " + string.Join("; ", missing) + ". Vanilla foliage left untouched.");
            return false;
        }

        private static MethodInfo FindRecordCommands(Type pass, Func<ParameterInfo[], bool> signature)
        {
            return pass.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .SingleOrDefault(m => m.Name == "RecordCommands" && signature(m.GetParameters()));
        }

        private static Func<object, T> Getter<T>(Type type, PropertyInfo property)
        {
            var instance = Expression.Parameter(typeof(object));
            return Expression.Lambda<Func<object, T>>(Expression.Convert(Expression.Property(Expression.Convert(instance, type), property), typeof(T)), instance).Compile();
        }

        private static int CallCount(MethodBase method, MethodInfo callee)
        {
            return PatchProcessor.GetOriginalInstructions(method).Count(i => i.Calls(callee));
        }

        private static IEnumerable<CodeInstruction> GenTranspiler(IEnumerable<CodeInstruction> code)
        {
            return code.Select(i => i.Calls(s_setTarget) ? new CodeInstruction(i) { opcode = OpCodes.Call, operand = AccessTools.Method(typeof(FoliageFix), nameof(SetTarget)) }
                : i.Calls(s_drawIndexed) ? new CodeInstruction(i) { opcode = OpCodes.Call, operand = AccessTools.Method(typeof(FoliageFix), nameof(Generate)) }
                : i);
        }

        private static IEnumerable<CodeInstruction> RenderTranspiler(IEnumerable<CodeInstruction> code)
        {
            return code.Select(i => i.Calls(s_drawAuto) ? new CodeInstruction(i) { opcode = OpCodes.Call, operand = AccessTools.Method(typeof(FoliageFix), nameof(Draw)) } : i);
        }

        private static void GenPrefix(int voxelMatId)
        {
            t_voxelMatId = voxelMatId;
        }

        private static void RenderPrefix(object stream)
        {
            t_stream = stream;
        }

        // Diagnostics: copies the first few generated draw arguments and points to staging buffers,
        // read back on the render thread after the generating pass's command list has run.
        private static int s_drawFound, s_drawMissing, s_probeCount;
        private static readonly List<(Buffer Args, Buffer Points, string Info)> s_probes = new List<(Buffer, Buffer, string)>();

        private static void Probe(DeviceContext context, Instances instances, int indexCount, int capacity, int[] strides, Format indexFormat)
        {
            if (Interlocked.Increment(ref s_probeCount) > 6)
                return;
            Buffer Staging(int size) => new Buffer(s_device, new BufferDescription(size, ResourceUsage.Staging, BindFlags.None, CpuAccessFlags.Read, ResourceOptionFlags.None, 0));
            var args = Staging(16);
            int bytes = Math.Min(64, capacity * 16);
            var points = Staging(bytes);
            context.CopyResource(instances.Args, args);
            context.CopySubresourceRegion(instances.Points, 0, new ResourceRegion(0, 0, 0, bytes, 1, 1), points, 0);
            string info = $"indices {indexCount}, capacity {capacity}, rock {instances.Rock}, strides {strides[0]}/{strides[1]}, {indexFormat}, mat {t_voxelMatId}";
            lock (s_probes)
                s_probes.Add((args, points, info));
        }

        private static void ReadProbes()
        {
            if (s_device == null)
                return;
            lock (s_probes)
            {
                foreach (var (args, points, info) in s_probes)
                {
                    try
                    {
                        var ctx = s_device.ImmediateContext;
                        var a = ctx.MapSubresource(args, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
                        var arg = new int[4];
                        System.Runtime.InteropServices.Marshal.Copy(a.DataPointer, arg, 0, 4);
                        ctx.UnmapSubresource(args, 0);
                        var p = ctx.MapSubresource(points, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
                        var pt = new float[Math.Min(16, points.Description.SizeInBytes / 4)];
                        System.Runtime.InteropServices.Marshal.Copy(p.DataPointer, pt, 0, pt.Length);
                        ctx.UnmapSubresource(points, 0);
                        var first = pt.Length >= 4 ? $"({pt[0]:0.##}, {pt[1]:0.##}, {pt[2]:0.##}) packed {BitConverter.ToUInt32(BitConverter.GetBytes(pt[3]), 0):X8}" : "none";
                        Log($"Probe: {info}; args {string.Join(",", arg)}; first point {first}");
                    }
                    catch (Exception e) { Log("Probe read failed: " + e.Message); }
                    args.Dispose();
                    points.Dispose();
                }
                s_probes.Clear();
            }
        }

        private static void DisposeFoliageBufferPostfix(object buffer)
        {
            if (buffer != null && s_instances.TryGetValue(buffer, out Instances instances))
            {
                s_instances.Remove(buffer);
                instances.Dispose();
            }
        }

        // Replaces RC.SetTarget(stream.Stream, 0): no stream-output target is bound, the buffer only names the stream.
        private static void SetTarget(object rc, object buffer, int offsets)
        {
            if (s_failed)
                s_setTarget.Invoke(rc, new[] { buffer, offsets });
            else
                t_stream = buffer;
        }

        // Replaces RC.DrawIndexed(stream.IndexCount, 0, 0) of the stream-output generation draw.
        private static void Generate(object rc, int indexCount, int startIndex, int baseVertex)
        {
            if (s_failed)
            {
                s_drawIndexed.Invoke(rc, new object[] { indexCount, startIndex, baseVertex });
                return;
            }

            var vertexBuffers = new Buffer[2];
            var strides = new int[2];
            var offsets = new int[2];
            Buffer indexBuffer = null;
            Buffer[] constants = null;
            try
            {
                DeviceContext context = s_deviceContext(rc);
                EnsureDevice(context);
                context.InputAssembler.GetVertexBuffers(0, 2, vertexBuffers, strides, offsets);
                context.InputAssembler.GetIndexBuffer(out indexBuffer, out Format indexFormat, out int indexOffset);
                constants = context.VertexShader.GetConstantBuffers(0, 8);
                if (vertexBuffers[0] == null || vertexBuffers[1] == null || indexBuffer == null || strides[0] != 16 || strides[1] != 8
                    || offsets[0] != 0 || offsets[1] != 0 || indexOffset != 0 || (indexFormat != Format.R16_UInt && indexFormat != Format.R32_UInt))
                {
                    LogOnce(ref s_badGeometryLogged, $"Unexpected voxel geometry binding (strides {strides[0]}/{strides[1]}, index {indexFormat}), cell foliage skipped");
                    return;
                }

                object stream = t_stream;
                int capacity = s_elementCount(stream);
                Instances instances = s_instances.GetValue(stream, _ => new Instances(s_device, capacity));
                instances.Rock = IsRock(t_voxelMatId);

                context.UpdateSubresource(instances.Rock ? RockArgs : GrassArgs, instances.Args);
                context.ComputeShader.SetConstantBuffers(0, constants);
                context.ComputeShader.SetShaderResources(0,
                    s_positions.Fill(s_device, context, vertexBuffers[0], Format.R32G32B32A32_UInt, 16),
                    s_normals.Fill(s_device, context, vertexBuffers[1], Format.R32G32_UInt, 8),
                    s_indices.Fill(s_device, context, indexBuffer, indexFormat, indexFormat == Format.R16_UInt ? 2 : 4));
                context.ComputeShader.SetUnorderedAccessViews(0, instances.PointsUav, instances.ArgsUav);
                context.ComputeShader.Set(s_generate);
                context.Dispatch((indexCount / 3 + 63) / 64, 1, 1);
                context.ComputeShader.SetShaderResources(0, 3, new ShaderResourceView[3]);
                context.ComputeShader.SetUnorderedAccessViews(0, new UnorderedAccessView[2]);
                context.ComputeShader.Set(null);
                Probe(context, instances, indexCount, capacity, strides, indexFormat);
            }
            catch (Exception e)
            {
                Fail(e);
            }
            finally
            {
                vertexBuffers[0]?.Dispose();
                vertexBuffers[1]?.Dispose();
                indexBuffer?.Dispose();
                if (constants != null)
                    foreach (Buffer constant in constants)
                        constant?.Dispose();
            }
        }

        // Replaces RC.DrawAuto(). Vanilla Begin/RecordCommands already bound render targets, rasterizer,
        // depth, blend, constant buffers, the foliage pixel shader and its textures.
        private static void Draw(object rc)
        {
            if (s_failed)
            {
                s_drawAuto.Invoke(rc, null);
                return;
            }

            try
            {
                object stream = t_stream;
                Instances instances = null;
                bool found = stream != null && s_instances.TryGetValue(stream, out instances);
                int n = found ? Interlocked.Increment(ref s_drawFound) : Interlocked.Increment(ref s_drawMissing);
                if (n == 1 || n == 1000)
                    Log($"Draw: found {s_drawFound}, missing {s_drawMissing}, stream {stream?.GetType().Name ?? "null"}");
                if (!found)
                    return;
                DeviceContext context = s_deviceContext(rc);
                context.GeometryShader.Set(null);
                context.VertexShader.Set(instances.Rock ? s_rockVs : s_grassVs);
                context.VertexShader.SetShaderResource(2, instances.PointsSrv);
                context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
                context.DrawInstancedIndirect(instances.Args, 0);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        // shortcut: the first device is kept; a D3D device recreation (adapter change) is not handled, rebuild objects per device if SE ever does that
        private static void EnsureDevice(DeviceContext context)
        {
            if (s_device != null)
                return;
            s_device = context.Device;
            s_generate = new ComputeShader(s_device, s_generateCode);
            s_grassVs = new VertexShader(s_device, s_grassCode);
            s_rockVs = new VertexShader(s_device, s_rockCode);
        }

        private static bool IsRock(int voxelMatId)
        {
            var table = (Array)s_materialTable.GetValue(null);
            object foliage = s_boxedValue.GetValue(s_materialFoliage.GetValue(table.GetValue(voxelMatId)));
            return Convert.ToInt32(s_foliageType.GetValue(foliage)) == 1;
        }

        private static bool s_badGeometryLogged;

        private static void LogOnce(ref bool logged, string message)
        {
            if (logged)
                return;
            logged = true;
            Log(message);
        }

        private static void Fail(Exception e)
        {
            if (s_failed)
                return;
            s_failed = true;
            Log("Runtime error, falling back to vanilla foliage: " + e);
        }

        private static byte[] Compile(string shadersRoot, string resource, string entryPoint, string profile, params ShaderMacro[] defines)
        {
            string source;
            using (Stream stream = typeof(FoliageFix).Assembly.GetManifestResourceStream(resource))
            using (var reader = new StreamReader(stream))
                source = reader.ReadToEnd();

            using (var include = new GameInclude(shadersRoot))
            using (CompilationResult result = ShaderBytecode.Compile(source, entryPoint, profile, ShaderFlags.OptimizationLevel3, EffectFlags.None, defines, include, resource))
            {
                if (result.HasErrors || result.Bytecode == null)
                    throw new InvalidOperationException($"{resource} {entryPoint} {profile} failed: {result.Message}");
                if (!string.IsNullOrWhiteSpace(result.Message))
                    Log($"{resource} {entryPoint} {profile} compiler output: {result.Message.Trim()}");
                return result.Bytecode.Data;
            }
        }

        // Resolves includes like the game's own include processor and turns the vanilla foliage geometry
        // shaders into plain functions so their code runs unchanged inside our compute and vertex shaders.
        private sealed class GameInclude : SharpDX.CallbackBase, Include
        {
            private readonly string m_root;
            private readonly Dictionary<Stream, string> m_directories = new Dictionary<Stream, string>();

            internal GameInclude(string root)
            {
                m_root = root;
            }

            public Stream Open(IncludeType type, string fileName, Stream parentStream)
            {
                string directory = parentStream != null && m_directories.TryGetValue(parentStream, out string parent) ? parent : m_root;
                string path = Path.Combine(directory, fileName);
                if (type != IncludeType.Local || !File.Exists(path))
                    path = Path.Combine(m_root, fileName);
                path = Path.GetFullPath(path);

                string text = File.ReadAllText(path);
                if (Path.GetDirectoryName(path).EndsWith("Foliage", StringComparison.OrdinalIgnoreCase))
                    text = Rewrite(text);

                var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                m_directories[stream] = Path.GetDirectoryName(path);
                return stream;
            }

            public void Close(Stream stream)
            {
                m_directories.Remove(stream);
                stream.Dispose();
            }

            private static string Rewrite(string text)
            {
                text = Regex.Replace(text, @"\[\s*maxvertexcount\s*\([^)]*\)\s*\]", "");
                text = Regex.Replace(text, @"TriangleStream\s*<\s*RenderingPixelInput\s*>", "VertexPicker");
                text = Regex.Replace(text, @"PointStream\s*<\s*FoliageStreamGeometryOutputVertex\s*>", "PointSink");
                text = Regex.Replace(text, @"\bpoint\s+RenderingVertexOutput\b", "RenderingVertexOutput");
                text = Regex.Replace(text, @"\btriangle\s+FoliageStreamVertex\b", "FoliageStreamVertex");
                return Regex.Replace(text, @":\s*SV_PrimitiveID", "");
            }
        }

        // Plain copy of a game voxel buffer with a typed SRV; the game's buffers have no shader-resource binding.
        private sealed class Mirror
        {
            private Buffer m_buffer;
            private ShaderResourceView m_srv;
            private Format m_format;

            internal ShaderResourceView Fill(Device device, DeviceContext context, Buffer source, Format format, int elementSize)
            {
                BufferDescription description = source.Description;
                if (m_buffer == null || m_format != format || m_buffer.Description.SizeInBytes < description.SizeInBytes)
                {
                    m_srv?.Dispose();
                    m_buffer?.Dispose();
                    int size = 1024;
                    while (size < description.SizeInBytes)
                        size *= 2;
                    // Keeps the source's option flags and structure stride: D3D11 rejects copies between buffers whose strides differ.
                    description.SizeInBytes = size;
                    description.BindFlags = BindFlags.ShaderResource;
                    description.Usage = ResourceUsage.Default;
                    description.CpuAccessFlags = CpuAccessFlags.None;
                    m_buffer = new Buffer(device, description);
                    m_srv = new ShaderResourceView(device, m_buffer, new ShaderResourceViewDescription
                    {
                        Format = format,
                        Dimension = ShaderResourceViewDimension.Buffer,
                        Buffer = new ShaderResourceViewDescription.BufferResource { FirstElement = 0, ElementCount = size / elementSize },
                    });
                    m_format = format;
                }

                context.CopySubresourceRegion(source, 0, null, m_buffer, 0);
                return m_srv;
            }
        }

        // Our generated foliage points and indirect draw arguments for one pooled vanilla stream buffer.
        private sealed class Instances : IDisposable
        {
            internal readonly Buffer Points, Args;
            internal readonly UnorderedAccessView PointsUav, ArgsUav;
            internal readonly ShaderResourceView PointsSrv;
            internal bool Rock;

            internal Instances(Device device, int capacity)
            {
                Points = new Buffer(device, new BufferDescription(capacity * 16, ResourceUsage.Default, BindFlags.UnorderedAccess | BindFlags.ShaderResource,
                    CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 16));
                PointsUav = new UnorderedAccessView(device, Points);
                PointsSrv = new ShaderResourceView(device, Points);
                Args = new Buffer(device, new BufferDescription(16, ResourceUsage.Default, BindFlags.UnorderedAccess, CpuAccessFlags.None,
                    ResourceOptionFlags.DrawIndirectArguments | ResourceOptionFlags.BufferAllowRawViews, 0));
                ArgsUav = new UnorderedAccessView(device, Args, new UnorderedAccessViewDescription
                {
                    Format = Format.R32_Typeless,
                    Dimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new UnorderedAccessViewDescription.BufferResource { FirstElement = 0, ElementCount = 4, Flags = UnorderedAccessViewBufferFlags.Raw },
                });
            }

            public void Dispose()
            {
                PointsUav.Dispose();
                PointsSrv.Dispose();
                Points.Dispose();
                ArgsUav.Dispose();
                Args.Dispose();
            }
        }
    }
}
