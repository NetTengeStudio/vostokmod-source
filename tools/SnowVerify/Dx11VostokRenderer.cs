using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Vostok.Weather;
using Device = SharpDX.Direct3D11.Device;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace VostokSnowVerify;

internal sealed partial class Dx11VostokRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FlatVertex
    {
        public float X, Y;
        public float R, G, B, A;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LightMapCbData
    {
        public Vector4 WorldBounds;
        public Vector4 Ambient;
        public Vector4 LampPosDir;
        public Vector4 LampParams;
        public Vector4 LampColor;
    }

    private sealed class MgfxCb : IDisposable
    {
        public readonly string Name;
        public readonly int Size;
        public readonly Dictionary<string, int> Offsets = new(StringComparer.Ordinal);
        public readonly Buffer GpuBuffer;
        private readonly byte[] staging;

        public MgfxCb(Device dev, string name, int size, List<(int paramIdx, int offset)> entries, List<string> paramNames)
        {
            Name = name;
            Size = ((size + 15) / 16) * 16;
            staging = new byte[Size];
            foreach (var (pIdx, off) in entries)
                if ((uint)pIdx < (uint)paramNames.Count)
                    Offsets[paramNames[pIdx]] = off;
            GpuBuffer = new Buffer(dev, Size, ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
        }

        public void BeginWrite() => Array.Clear(staging, 0, staging.Length);

        public void SetMatrix(string name, Matrix m)
        {
            if (!Offsets.TryGetValue(name, out int off)) return;
            WriteStruct(off, Matrix.Transpose(m));
        }

        public void SetVector4(string name, Vector4 v)
        {
            if (!Offsets.TryGetValue(name, out int off)) return;
            WriteStruct(off, v);
        }

        public void SetVector3(string name, Vector3 v)
        {
            if (!Offsets.TryGetValue(name, out int off)) return;
            WriteStruct(off, v);
        }

        public void SetFloat(string name, float v)
        {
            if (!Offsets.TryGetValue(name, out int off)) return;
            WriteStruct(off, v);
        }

        private unsafe void WriteStruct<T>(int off, T val) where T : unmanaged
        {
            int sz = sizeof(T);
            if (off < 0 || off + sz > staging.Length) return;
            fixed (byte* p = &staging[off])
                *(T*)p = val;
        }

        public void Upload(DeviceContext ctx)
        {
            DataBox box = ctx.MapSubresource(GpuBuffer, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            Marshal.Copy(staging, 0, box.DataPointer, staging.Length);
            ctx.UnmapSubresource(GpuBuffer, 0);
        }

        public void Dispose() => GpuBuffer?.Dispose();
    }

    private sealed class MgfxShaderInfo
    {
        public bool IsVertex;
        public byte[] Bytecode;
        public int[] CbIndices;
        public readonly List<(int texSlot, int sampSlot, int paramIdx, string sampName)> Samplers = new();
    }

    private readonly Device device;
    private readonly DeviceContext ctx;

    private readonly List<MgfxCb> cbs = new();
    private readonly List<string> paramNames = new();
    private readonly Dictionary<string, (MgfxShaderInfo Vs, MgfxShaderInfo Ps)> techniques = new(StringComparer.Ordinal);

    private readonly VertexShader chainCoverVs, airVs;
    private readonly PixelShader chainCoverPs, airPowderPs, airClodsPs;
    private readonly MgfxShaderInfo chainVsInfo, chainPsInfo, airVsInfo, airPowderPsInfo, airClodsPsInfo;
    private readonly InputLayout chainLayout, airLayout;

    private readonly ShaderResourceView albedoSrv;
    private readonly SamplerState wrapLinearSampler, clampPointSampler, clampLinearSampler;

    private readonly VertexShader flatVs;
    private readonly PixelShader flatPs;
    private readonly InputLayout flatLayout;
    private readonly Buffer flatCb;

    private readonly VertexShader lightMapVs;
    private readonly PixelShader lightMapPs;
    private readonly Buffer lightMapCb;

    private readonly BlendState alphaBlend;
    private readonly BlendState lightMapMultiplyBlend;
    private readonly RasterizerState cullNone;
    private readonly DepthStencilState noDepth;

    private Texture2D rtTex;
    private RenderTargetView rtv;
    private Texture2D stagingTex;
    private int rtW, rtH;

    private Texture2D lmTex;
    private RenderTargetView lmRtv;
    private ShaderResourceView lmSrv;
    private int lmW, lmH;

    public string AdapterName { get; }

    public Dx11VostokRenderer(string snowMgfxPath, string albedoPath)
    {
        DeviceCreationFlags flags = DeviceCreationFlags.None;
        try
        {
            device = new Device(DriverType.Hardware, flags);
            using var dxgiDev = device.QueryInterface<SharpDX.DXGI.Device>();
            AdapterName = dxgiDev.Adapter.Description.Description.Trim();
        }
        catch
        {
            device = new Device(DriverType.Warp, flags);
            AdapterName = "Microsoft WARP";
        }
        ctx = device.ImmediateContext;

        ParseMgfx8(File.ReadAllBytes(snowMgfxPath));

        (chainVsInfo, chainPsInfo) = techniques["ChainCover"];
        (airVsInfo, airPowderPsInfo) = techniques["AirPowder"];
        (_, airClodsPsInfo) = techniques["AirClods"];

        chainCoverVs = new VertexShader(device, chainVsInfo.Bytecode);
        chainCoverPs = new PixelShader(device, chainPsInfo.Bytecode);
        airVs = new VertexShader(device, airVsInfo.Bytecode);
        airPowderPs = new PixelShader(device, airPowderPsInfo.Bytecode);
        airClodsPs = new PixelShader(device, airClodsPsInfo.Bytecode);

        chainLayout = new InputLayout(device, chainVsInfo.Bytecode, new[]
        {
            new InputElement("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElement("TEXCOORD", 0, Format.R32G32B32A32_Float, 8, 0),
            new InputElement("TEXCOORD", 1, Format.R32G32B32A32_Float, 24, 0),
            new InputElement("TEXCOORD", 2, Format.R32G32B32A32_Float, 40, 0)
        });
        airLayout = new InputLayout(device, airVsInfo.Bytecode, new[]
        {
            new InputElement("POSITION", 0, Format.R32G32B32A32_Float, 0, 0),
            new InputElement("TEXCOORD", 0, Format.R32G32B32A32_Float, 16, 0),
            new InputElement("TEXCOORD", 1, Format.R32G32B32A32_Float, 32, 0),
            new InputElement("TEXCOORD", 2, Format.R32G32B32A32_Float, 48, 0)
        });

        albedoSrv = LoadRealPngAlbedoWithMips(device, albedoPath);
        wrapLinearSampler = new SamplerState(device, new SamplerStateDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            MaximumLod = float.MaxValue
        });
        clampPointSampler = new SamplerState(device, new SamplerStateDescription
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaximumLod = float.MaxValue
        });
        clampLinearSampler = new SamplerState(device, new SamplerStateDescription
        {
            Filter = Filter.MinMagLinearMipPoint,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaximumLod = float.MaxValue
        });

        const string flatHlsl = @"
cbuffer FlatCB : register(b0) { float4x4 Mat; };
struct Vin { float2 Pos : POSITION0; float4 Col : COLOR0; };
struct Vout { float4 Pos : SV_POSITION; float4 Col : COLOR0; };
Vout VS(Vin i) { Vout o; o.Pos = mul(float4(i.Pos, 0, 1), Mat); o.Col = i.Col; return o; }
float4 PS(Vout i) : SV_TARGET0 { return i.Col; }
";
        using (var vsBc = ShaderBytecode.Compile(flatHlsl, "VS", "vs_4_0"))
        using (var psBc = ShaderBytecode.Compile(flatHlsl, "PS", "ps_4_0"))
        {
            flatVs = new VertexShader(device, vsBc);
            flatPs = new PixelShader(device, psBc);
            flatLayout = new InputLayout(device, vsBc, new[]
            {
                new InputElement("POSITION", 0, Format.R32G32_Float, 0, 0),
                new InputElement("COLOR", 0, Format.R32G32B32A32_Float, 8, 0)
            });
        }
        flatCb = new Buffer(device, 64, ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

        const string lmHlsl = @"
cbuffer LightCB : register(b0) {
    float4 WorldBounds;
    float4 Ambient;
    float4 LampPosDir;
    float4 LampParams;
    float4 LampColor;
};
struct Vout { float4 Pos : SV_POSITION; float2 Uv : TEXCOORD0; };
Vout VS(uint id : SV_VertexID) {
    float2 uv = float2((id << 1) & 2, id & 2);
    Vout o;
    o.Pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    o.Uv = uv;
    return o;
}
float4 PS(Vout i) : SV_TARGET0 {
    float2 w = float2(WorldBounds.x + i.Uv.x * WorldBounds.z, WorldBounds.y + (1.0 - i.Uv.y) * WorldBounds.w);
    float3 light = Ambient.rgb;
    if (LampParams.w > 0.5) {
        float2 toP = w - LampPosDir.xy;
        float dist = length(toP);
        float2 dir = toP / max(dist, 0.001);
        float cone = smoothstep(LampParams.y, min(0.995, LampParams.y + 0.16), dot(dir, normalize(LampPosDir.zw)));
        float atten = pow(saturate(1.0 - dist / max(LampParams.x, 0.01)), LampParams.z);
        float nearGlow = exp(-dist * 1.45) * 0.30;
        light += LampColor.rgb * LampColor.w * (cone * atten + nearGlow);
    }
    return float4(saturate(light * Ambient.w), 1.0);
}
";
        using (var vsBc = ShaderBytecode.Compile(lmHlsl, "VS", "vs_4_0"))
        using (var psBc = ShaderBytecode.Compile(lmHlsl, "PS", "ps_4_0"))
        {
            lightMapVs = new VertexShader(device, vsBc);
            lightMapPs = new PixelShader(device, psBc);
        }
        lightMapCb = new Buffer(device, Marshal.SizeOf<LightMapCbData>(), ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

        var abDesc = new BlendStateDescription();
        abDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            IsBlendEnabled = true,
            SourceBlend = BlendOption.SourceAlpha,
            DestinationBlend = BlendOption.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceAlphaBlend = BlendOption.One,
            DestinationAlphaBlend = BlendOption.InverseSourceAlpha,
            AlphaBlendOperation = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteMaskFlags.All
        };
        alphaBlend = new BlendState(device, abDesc);

        var mulDesc = new BlendStateDescription();
        mulDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            IsBlendEnabled = true,
            SourceBlend = BlendOption.DestinationColor,
            DestinationBlend = BlendOption.Zero,
            BlendOperation = BlendOperation.Add,
            SourceAlphaBlend = BlendOption.One,
            DestinationAlphaBlend = BlendOption.Zero,
            AlphaBlendOperation = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteMaskFlags.All
        };
        lightMapMultiplyBlend = new BlendState(device, mulDesc);

        cullNone = new RasterizerState(device, new RasterizerStateDescription
        {
            CullMode = CullMode.None,
            FillMode = FillMode.Solid,
            IsScissorEnabled = false
        });
        noDepth = new DepthStencilState(device, new DepthStencilStateDescription
        {
            IsDepthEnabled = false,
            DepthWriteMask = DepthWriteMask.Zero
        });
    }

    private void ParseMgfx8(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var br = new BinaryReader(ms);
        if (br.ReadByte() != 'M' || br.ReadByte() != 'G' || br.ReadByte() != 'F' || br.ReadByte() != 'X')
            throw new InvalidDataException("Bad MGFX magic");
        byte ver = br.ReadByte();
        byte prof = br.ReadByte();
        if (ver != 8 || prof != 1)
            throw new InvalidDataException($"Expected MGFX v8 DX11 (8,1), got ({ver},{prof})");
        _ = br.ReadInt32(); // EffectKey

        // 1. Constant buffer specs
        int cbCnt = br.ReadByte();
        var rawCbs = new List<(string name, int size, List<(int pIdx, int off)> entries)>(cbCnt);
        for (int c = 0; c < cbCnt; c++)
        {
            string name = br.ReadString();
            int size = br.ReadInt16();
            int pcnt = br.ReadByte();
            var entries = new List<(int, int)>(pcnt);
            for (int i = 0; i < pcnt; i++) entries.Add((br.ReadByte(), br.ReadUInt16()));
            rawCbs.Add((name, size, entries));
        }

        // 2. Shaders
        int shCnt = br.ReadByte();
        var shaders = new List<MgfxShaderInfo>(shCnt);
        for (int s = 0; s < shCnt; s++)
        {
            var sh = new MgfxShaderInfo { IsVertex = br.ReadBoolean() };
            int slen = br.ReadInt32();
            sh.Bytecode = br.ReadBytes(slen);
            int scnt = br.ReadByte();
            for (int k = 0; k < scnt; k++)
            {
                _ = br.ReadByte(); // sampler type
                int texSlot = br.ReadByte();
                int sampSlot = br.ReadByte();
                if (br.ReadBoolean()) br.BaseStream.Position += 20; // sampler state
                string sName = br.ReadString();
                int pIdx = br.ReadByte();
                sh.Samplers.Add((texSlot, sampSlot, pIdx, sName));
            }
            int shCbs = br.ReadByte();
            sh.CbIndices = new int[shCbs];
            for (int k = 0; k < shCbs; k++) sh.CbIndices[k] = br.ReadByte();
            int acnt = br.ReadByte();
            for (int a = 0; a < acnt; a++) { _ = br.ReadString(); _ = br.ReadByte(); _ = br.ReadByte(); _ = br.ReadInt16(); }
            shaders.Add(sh);
        }

        // 3. Parameters
        void ReadParams(List<string> topLevel)
        {
            int cnt = br.ReadByte();
            for (int i = 0; i < cnt; i++)
            {
                _ = br.ReadByte(); // class
                byte typ = br.ReadByte();
                string name = br.ReadString();
                _ = br.ReadString(); // semantic
                int ann = br.ReadByte();
                if (ann != 0) throw new InvalidDataException("Annotations unsupported");
                int rows = br.ReadByte(), cols = br.ReadByte();
                int eStart = (int)br.BaseStream.Position;
                ReadParams(null);
                int mStart = (int)br.BaseStream.Position;
                ReadParams(null);
                bool emptyChildren = (mStart - eStart == 1) && ((int)br.BaseStream.Position - mStart == 1);
                if (emptyChildren && (typ == 1 || typ == 2 || typ == 3))
                    br.BaseStream.Position += rows * cols * 4;
                topLevel?.Add(name);
            }
        }
        ReadParams(paramNames);

        foreach (var rc in rawCbs)
            cbs.Add(new MgfxCb(device, rc.name, rc.size, rc.entries, paramNames));

        // 4. Techniques
        int tcnt = br.ReadByte();
        for (int t = 0; t < tcnt; t++)
        {
            string tName = br.ReadString();
            _ = br.ReadByte(); // annotations
            int pcnt = br.ReadByte();
            for (int k = 0; k < pcnt; k++)
            {
                _ = br.ReadString(); // pass name
                _ = br.ReadByte();   // annotations
                int vsIdx = br.ReadByte();
                int psIdx = br.ReadByte();
                if (br.ReadBoolean()) br.BaseStream.Position += 15;
                if (br.ReadBoolean()) br.BaseStream.Position += 24;
                if (br.ReadBoolean()) br.BaseStream.Position += 12;
                if (k == 0) techniques[tName] = (shaders[vsIdx], shaders[psIdx]);
            }
        }
    }

    private void BindTechniqueCbs(MgfxShaderInfo vs, MgfxShaderInfo ps, Action<MgfxCb> fill)
    {
        // VS and PS in MGFX can share the same $Globals CB index; fill and upload each unique CB once!
        var uploaded = new HashSet<int>();
        for (int slot = 0; slot < vs.CbIndices.Length; slot++)
        {
            int idx = vs.CbIndices[slot];
            MgfxCb cb = cbs[idx];
            if (uploaded.Add(idx)) { cb.BeginWrite(); fill(cb); cb.Upload(ctx); }
            ctx.VertexShader.SetConstantBuffer(slot, cb.GpuBuffer);
        }
        for (int slot = 0; slot < ps.CbIndices.Length; slot++)
        {
            int idx = ps.CbIndices[slot];
            MgfxCb cb = cbs[idx];
            if (uploaded.Add(idx)) { cb.BeginWrite(); fill(cb); cb.Upload(ctx); }
            ctx.PixelShader.SetConstantBuffer(slot, cb.GpuBuffer);
        }
    }

    public void BeginTarget(int width, int height, Color4 clearColor)
    {
        if (rtTex == null || rtW != width || rtH != height)
        {
            rtv?.Dispose(); rtTex?.Dispose(); stagingTex?.Dispose();
            rtW = width; rtH = height;
            rtTex = new Texture2D(device, new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget
            });
            rtv = new RenderTargetView(device, rtTex);
            stagingTex = new Texture2D(device, new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CpuAccessFlags = CpuAccessFlags.Read
            });
        }
        ctx.OutputMerger.SetTargets(rtv);
        ctx.Rasterizer.SetViewport(0, 0, width, height);
        ctx.ClearRenderTargetView(rtv, clearColor);
    }

    public void SetViewport(int x, int y, int width, int height) => ctx.Rasterizer.SetViewport(x, y, width, height);

    public Matrix MakeWorldOrtho(float left, float right, float bottom, float top)
    {
        float sx = 2f / (right - left);
        float sy = 2f / (top - bottom);
        float tx = -(right + left) / (right - left);
        float ty = -(top + bottom) / (top - bottom);
        return new Matrix(sx, 0f, 0f, 0f, 0f, -sy, 0f, 0f, 0f, 0f, 1f, 0f, tx, ty, 0f, 1f);
    }

    public ShaderResourceView PrepareLightMapTexture(int width, int height,
        float left, float right, float bottom, float top,
        Color3 ambient, float gain, Vector2 lampPos, Vector2 lampDir, float lampRange,
        float cosHalfAngle, float falloff, Color3 lampColor, float lampIntensity, bool lampEnabled)
    {
        if (lmTex == null || lmW != width || lmH != height)
        {
            lmSrv?.Dispose(); lmRtv?.Dispose(); lmTex?.Dispose();
            lmW = width; lmH = height;
            lmTex = new Texture2D(device, new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
            });
            lmRtv = new RenderTargetView(device, lmTex);
            lmSrv = new ShaderResourceView(device, lmTex);
        }

        ctx.PixelShader.SetShaderResources(0, (ShaderResourceView)null, null, null);
        ctx.OutputMerger.SetTargets(lmRtv);
        ctx.Rasterizer.SetViewport(0, 0, width, height);

        var cb = new LightMapCbData
        {
            WorldBounds = new Vector4(left, bottom, right - left, top - bottom),
            Ambient = new Vector4(ambient.Red, ambient.Green, ambient.Blue, gain),
            LampPosDir = new Vector4(lampPos.X, lampPos.Y, lampDir.X, lampDir.Y),
            LampParams = new Vector4(lampRange, cosHalfAngle, falloff, lampEnabled ? 1f : 0f),
            LampColor = new Vector4(lampColor.Red, lampColor.Green, lampColor.Blue, lampIntensity)
        };
        DataBox box = ctx.MapSubresource(lightMapCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
        Marshal.StructureToPtr(cb, box.DataPointer, false);
        ctx.UnmapSubresource(lightMapCb, 0);

        ctx.InputAssembler.InputLayout = null;
        ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        ctx.VertexShader.Set(lightMapVs);
        ctx.PixelShader.Set(lightMapPs);
        ctx.PixelShader.SetConstantBuffer(0, lightMapCb);
        ctx.OutputMerger.SetBlendState(null);
        ctx.OutputMerger.SetDepthStencilState(noDepth);
        ctx.Rasterizer.State = cullNone;
        ctx.Draw(3, 0);

        ctx.OutputMerger.SetTargets(rtv);
        return lmSrv;
    }

    public unsafe void DrawChainCoverPass(
        SnowProfileAtlas atlas, SnowChainMesh mesh, Matrix worldToClip,
        Vector2 sunDir, float directSun, float lightLevel, Vector3 skyTint,
        Vector2 camWorld, float pixelMetres, float passLayer,
        ShaderResourceView lightMapSrv = null, float timeSeconds = 0f, bool debugPass1Highlight = false, Vector4 presentedTyre = default)
    {
        if (atlas == null || mesh == null || mesh.IndexCount == 0 || mesh.VertexCount == 0) return;

        int w = atlas.Width, h = atlas.Height;
        var cpuAtlas = atlas.CpuAtlasData;
        ShaderResourceView profileSrv;
        Texture2D profileTex;
        GCHandle hPin = GCHandle.Alloc(cpuAtlas, GCHandleType.Pinned);
        try
        {
            var dataBox = new DataBox(hPin.AddrOfPinnedObject(), w * 8, 0);
            profileTex = new Texture2D(device, new Texture2DDescription
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1,
                Format = Format.R16G16B16A16_Float, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource
            }, new[] { dataBox });
            profileSrv = new ShaderResourceView(device, profileTex);
        }
        finally { hPin.Free(); }

        using (profileTex)
        using (profileSrv)
        using (var vb = Buffer.Create(device, BindFlags.VertexBuffer, mesh.CpuVertices, mesh.VertexCount * 56))
        using (var ib = Buffer.Create(device, BindFlags.IndexBuffer, mesh.CpuIndices, mesh.IndexCount * 4))
        {
            bool hasLm = lightMapSrv != null;
            BindTechniqueCbs(chainVsInfo, chainPsInfo, cb =>
            {
                cb.SetMatrix("MatrixTransform", worldToClip);
                cb.SetVector4("Sun", new Vector4(sunDir.X, sunDir.Y, directSun, lightLevel));
                cb.SetVector4("Sky", new Vector4(skyTint, 1f));
                cb.SetVector3("CameraWorld", new Vector3(camWorld.X, camWorld.Y, 1f));
                cb.SetFloat("PixelMetres", pixelMetres);
                cb.SetFloat("MaterialPass", 0f);
                cb.SetFloat("PassLayer", passLayer);
                cb.SetVector4("TyreLips", presentedTyre);
                cb.SetVector4("FrontSkirtParams", new Vector4(
                    Vostok.Weather.Snow.SnowTuning.FrontLipRatio,
                    Vostok.Weather.Snow.SnowTuning.FrontSkirtOpaque,
                    Vostok.Weather.Snow.SnowTuning.FrontSkirtFadeEnd,
                    debugPass1Highlight ? 1f : 0f));
                cb.SetVector4("AtlasInfo", new Vector4(
                    1f / SnowProfileAtlas.AtlasWidth,
                    1f / Math.Max(1, h),
                    SnowProfileAtlas.PadTexels,
                    Vostok.Weather.Snow.SnowTopology.NodeSpacing));
                cb.SetVector4("LightMapParams", new Vector4(
                    hasLm ? 1f / Math.Max(1, lmW) : 0f,
                    hasLm ? 1f / Math.Max(1, lmH) : 0f,
                    hasLm ? 1f : 0f,
                    timeSeconds));
            });

            ctx.InputAssembler.InputLayout = chainLayout;
            ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(vb, 56, 0));
            ctx.InputAssembler.SetIndexBuffer(ib, Format.R32_UInt, 0);

            ctx.VertexShader.Set(chainCoverVs);
            ctx.PixelShader.Set(chainCoverPs);

            foreach (var (texSlot, sampSlot, pIdx, _) in chainPsInfo.Samplers)
            {
                string pName = (uint)pIdx < (uint)paramNames.Count ? paramNames[pIdx] : "";
                if (pName == "SnowProfile")
                {
                    ctx.PixelShader.SetShaderResource(texSlot, profileSrv);
                    ctx.PixelShader.SetSampler(sampSlot, clampPointSampler);
                }
                else if (pName == "CoverAlbedo")
                {
                    ctx.PixelShader.SetShaderResource(texSlot, albedoSrv);
                    ctx.PixelShader.SetSampler(sampSlot, wrapLinearSampler);
                }
                else if (pName == "LightMapTex")
                {
                    ctx.PixelShader.SetShaderResource(texSlot, lightMapSrv);
                    ctx.PixelShader.SetSampler(sampSlot, clampLinearSampler);
                }
            }

            ctx.OutputMerger.SetBlendState(alphaBlend);
            ctx.OutputMerger.SetDepthStencilState(noDepth);
            ctx.Rasterizer.State = cullNone;
            ctx.DrawIndexed(mesh.IndexCount, 0, 0);

            ctx.PixelShader.SetShaderResources(0, (ShaderResourceView)null, null, null);
        }
    }

    public void DrawAirVfx(SnowVertex[] powderVerts, int powderCount, SnowVertex[] clodVerts, int clodCount,
        Matrix worldToClip, Vector2 sunDir, float directSun, float lightLevel, Vector3 skyTint,
        Vector2 camWorld, float pixelMetres)
    {
        if (powderCount < 3 && clodCount < 3) return;

        void FillAll(MgfxCb cb)
        {
            cb.SetMatrix("MatrixTransform", worldToClip);
            cb.SetVector4("Sun", new Vector4(sunDir.X, sunDir.Y, directSun, lightLevel));
            cb.SetVector4("Sky", new Vector4(skyTint, 1f));
            cb.SetVector3("CameraWorld", new Vector3(camWorld.X, camWorld.Y, 1f));
            cb.SetFloat("PixelMetres", pixelMetres);
            cb.SetFloat("MaterialPass", 0f);
        }

        ctx.InputAssembler.InputLayout = airLayout;
        ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        ctx.VertexShader.Set(airVs);
        ctx.OutputMerger.SetBlendState(alphaBlend);
        ctx.OutputMerger.SetDepthStencilState(noDepth);
        ctx.Rasterizer.State = cullNone;

        void BindAirSamplers(MgfxShaderInfo psInfo)
        {
            foreach (var (texSlot, sampSlot, pIdx, _) in psInfo.Samplers)
            {
                string pName = (uint)pIdx < (uint)paramNames.Count ? paramNames[pIdx] : "";
                if (pName == "CoverAlbedo")
                {
                    ctx.PixelShader.SetShaderResource(texSlot, albedoSrv);
                    ctx.PixelShader.SetSampler(sampSlot, wrapLinearSampler);
                }
            }
        }

        if (powderCount >= 3)
        {
            BindTechniqueCbs(airVsInfo, airPowderPsInfo, FillAll);
            BindAirSamplers(airPowderPsInfo);
            using var vb = Buffer.Create(device, BindFlags.VertexBuffer, powderVerts, powderCount * 64);
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(vb, 64, 0));
            ctx.PixelShader.Set(airPowderPs);
            ctx.Draw(powderCount, 0);
        }
        if (clodCount >= 3)
        {
            BindTechniqueCbs(airVsInfo, airClodsPsInfo, FillAll);
            BindAirSamplers(airClodsPsInfo);
            using var vb = Buffer.Create(device, BindFlags.VertexBuffer, clodVerts, clodCount * 64);
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(vb, 64, 0));
            ctx.PixelShader.Set(airClodsPs);
            ctx.Draw(clodCount, 0);
        }
        ctx.PixelShader.SetShaderResources(0, (ShaderResourceView)null, null, null, null);
    }

    public void ApplyLightMapComposite(float left, float right, float bottom, float top,
        Color3 ambient, float gain, Vector2 lampPos, Vector2 lampDir, float lampRange,
        float cosHalfAngle, float falloff, Color3 lampColor, float lampIntensity, bool lampEnabled)
    {
        var cb = new LightMapCbData
        {
            WorldBounds = new Vector4(left, bottom, right - left, top - bottom),
            Ambient = new Vector4(ambient.Red, ambient.Green, ambient.Blue, gain),
            LampPosDir = new Vector4(lampPos.X, lampPos.Y, lampDir.X, lampDir.Y),
            LampParams = new Vector4(lampRange, cosHalfAngle, falloff, lampEnabled ? 1f : 0f),
            LampColor = new Vector4(lampColor.Red, lampColor.Green, lampColor.Blue, lampIntensity)
        };
        DataBox box = ctx.MapSubresource(lightMapCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
        Marshal.StructureToPtr(cb, box.DataPointer, false);
        ctx.UnmapSubresource(lightMapCb, 0);

        ctx.InputAssembler.InputLayout = null;
        ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        ctx.VertexShader.Set(lightMapVs);
        ctx.PixelShader.Set(lightMapPs);
        ctx.PixelShader.SetConstantBuffer(0, lightMapCb);
        ctx.OutputMerger.SetBlendState(lightMapMultiplyBlend);
        ctx.OutputMerger.SetDepthStencilState(noDepth);
        ctx.Rasterizer.State = cullNone;
        ctx.Draw(3, 0);
    }

    private readonly List<FlatVertex> flatVerts = new(4096);
    public void ClearFlat() => flatVerts.Clear();
    public void AddQuad(float x0, float y0, float x1, float y1, Color4 c) => AddQuadGrad(x0, y0, x1, y1, c, c, c, c);

    public void AddQuadGrad(float x0, float y0, float x1, float y1, Color4 bl, Color4 br, Color4 tl, Color4 tr)
    {
        float dy0 = -y0, dy1 = -y1;
        flatVerts.Add(new FlatVertex { X = x0, Y = dy0, R = bl.Red, G = bl.Green, B = bl.Blue, A = bl.Alpha });
        flatVerts.Add(new FlatVertex { X = x1, Y = dy0, R = br.Red, G = br.Green, B = br.Blue, A = br.Alpha });
        flatVerts.Add(new FlatVertex { X = x0, Y = dy1, R = tl.Red, G = tl.Green, B = tl.Blue, A = tl.Alpha });
        flatVerts.Add(new FlatVertex { X = x1, Y = dy0, R = br.Red, G = br.Green, B = br.Blue, A = br.Alpha });
        flatVerts.Add(new FlatVertex { X = x1, Y = dy1, R = tr.Red, G = tr.Green, B = tr.Blue, A = tr.Alpha });
        flatVerts.Add(new FlatVertex { X = x0, Y = dy1, R = tl.Red, G = tl.Green, B = tl.Blue, A = tl.Alpha });
    }

    public void AddPoly4(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, Color4 c)
    {
        flatVerts.Add(new FlatVertex { X = p0.X, Y = -p0.Y, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
        flatVerts.Add(new FlatVertex { X = p1.X, Y = -p1.Y, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
        flatVerts.Add(new FlatVertex { X = p2.X, Y = -p2.Y, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
        flatVerts.Add(new FlatVertex { X = p0.X, Y = -p0.Y, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
        flatVerts.Add(new FlatVertex { X = p2.X, Y = -p2.Y, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
        flatVerts.Add(new FlatVertex { X = p3.X, Y = -p3.Y, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
    }

    public void AddOrientedBox(float cx, float cy, float halfW, float halfH, float angle, Color4 c)
    {
        float ca = MathF.Cos(angle), sa = MathF.Sin(angle);
        Vector2 dx = new(ca * halfW, sa * halfW);
        Vector2 dy = new(-sa * halfH, ca * halfH);
        Vector2 cen = new(cx, cy);
        AddPoly4(cen - dx - dy, cen + dx - dy, cen + dx + dy, cen - dx + dy, c);
    }

    public void AddDisc(float cx, float cy, float rx, float ry, Color4 c, int segs = 16)
    {
        for (int i = 0; i < segs; i++)
        {
            float a0 = i * MathF.Tau / segs;
            float a1 = (i + 1) * MathF.Tau / segs;
            flatVerts.Add(new FlatVertex { X = cx, Y = -cy, R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
            flatVerts.Add(new FlatVertex { X = cx + MathF.Cos(a0) * rx, Y = -(cy + MathF.Sin(a0) * ry), R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
            flatVerts.Add(new FlatVertex { X = cx + MathF.Cos(a1) * rx, Y = -(cy + MathF.Sin(a1) * ry), R = c.Red, G = c.Green, B = c.Blue, A = c.Alpha });
        }
    }

    public void AddSegment(Vector2 a, Vector2 b, float halfThick, Color4 c)
    {
        Vector2 d = b - a;
        float len = d.Length();
        if (len < 1e-4f) return;
        Vector2 n = new(-d.Y / len * halfThick, d.X / len * halfThick);
        AddPoly4(a - n, b - n, b + n, a + n, c);
    }

    public void FlushFlat(Matrix worldToClip)
    {
        if (flatVerts.Count == 0) return;
        Matrix mT = Matrix.Transpose(worldToClip);
        DataBox box = ctx.MapSubresource(flatCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
        Marshal.StructureToPtr(mT, box.DataPointer, false);
        ctx.UnmapSubresource(flatCb, 0);

        FlatVertex[] arr = flatVerts.ToArray();
        using var vb = Buffer.Create(device, BindFlags.VertexBuffer, arr);
        ctx.InputAssembler.InputLayout = flatLayout;
        ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(vb, Marshal.SizeOf<FlatVertex>(), 0));
        ctx.VertexShader.Set(flatVs);
        ctx.VertexShader.SetConstantBuffer(0, flatCb);
        ctx.PixelShader.Set(flatPs);
        ctx.OutputMerger.SetBlendState(alphaBlend);
        ctx.OutputMerger.SetDepthStencilState(noDepth);
        ctx.Rasterizer.State = cullNone;
        ctx.Draw(arr.Length, 0);
        flatVerts.Clear();
    }

    public void SavePng(string path) => PngCodec.WriteRgbaPng(path, rtW, rtH, ReadPixels());

    public byte[] ReadPixels()
    {
        ctx.CopyResource(rtTex, stagingTex);
        DataBox box = ctx.MapSubresource(stagingTex, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
        try
        {
            byte[] rgba = new byte[rtW * rtH * 4];
            for (int y = 0; y < rtH; y++)
                Marshal.Copy(IntPtr.Add(box.DataPointer, y * box.RowPitch), rgba, y * rtW * 4, rtW * 4);
            return rgba;
        }
        finally { ctx.UnmapSubresource(stagingTex, 0); }
    }

    private static ShaderResourceView LoadRealPngAlbedoWithMips(Device dev, string pngPath)
    {
        if (!File.Exists(pngPath))
            throw new FileNotFoundException("Production crystal-albedo.png missing", pngPath);
        (int w, int h, byte[] rawRgba) = PngCodec.ReadRgbaPng(pngPath);

        // Bake identical RGBA Polar Material Map as production SnowSurfaceRenderer.BakePolarMaterialPixels:
        //   R = contrast-stretched granular height, G/B = tileable Sobel micro-normals, A = angular fracture/sparkle mask
        int n = w * h;
        float[] hf = new float[n];
        float minL = 1f, maxL = 0f;
        for (int i = 0; i < n; i++)
        {
            float l = rawRgba[i * 4] * (1f / 255f);
            hf[i] = l;
            if (l < minL) minL = l;
            if (l > maxL) maxL = l;
        }
        float invSpan = 1f / MathF.Max(0.04f, maxL - minL);
        for (int i = 0; i < n; i++)
        {
            float s = Math.Clamp((hf[i] - minL) * invSpan, 0f, 1f);
            hf[i] = s * s * (3f - 2f * s);
        }

        byte[] rgba = new byte[n * 4];
        int maskX = w - 1, maskY = h - 1;
        const float normalGain = 2.65f;
        for (int y = 0; y < h; y++)
        {
            int ym = (y - 1) & maskY, yp = (y + 1) & maskY;
            int rM = ym * w, r0 = y * w, rP = yp * w;
            for (int x = 0; x < w; x++)
            {
                int xm = (x - 1) & maskX, xp = (x + 1) & maskX;
                float tl = hf[rM + xm], tc = hf[rM + x], tr = hf[rM + xp];
                float ml = hf[r0 + xm], mc = hf[r0 + x], mr = hf[r0 + xp];
                float bl = hf[rP + xm], bc = hf[rP + x], br = hf[rP + xp];

                float gx = (tr + 2f * mr + br) - (tl + 2f * ml + bl);
                float gy = (bl + 2f * bc + br) - (tl + 2f * tc + tr);
                float nx = -gx * normalGain, ny = -gy * normalGain;
                float invLen = 1f / MathF.Sqrt(nx * nx + ny * ny + 1f);
                nx *= invLen; ny *= invLen;

                float avgNbr = (tl + tc + tr + ml + mr + bl + bc + br) * 0.125f;
                float lap = MathF.Max(0f, mc - avgNbr) * 4.5f;
                float grad = MathF.Sqrt(gx * gx + gy * gy) * 1.15f;
                float fracture = Math.Clamp(lap * 0.70f + grad * 0.55f + mc * 0.18f, 0f, 1f);

                int dst = (r0 + x) * 4;
                rgba[dst]     = (byte)Math.Clamp((int)MathF.Round(mc * 255f), 0, 255);
                rgba[dst + 1] = (byte)Math.Clamp((int)MathF.Round((nx * 0.5f + 0.5f) * 255f), 0, 255);
                rgba[dst + 2] = (byte)Math.Clamp((int)MathF.Round((ny * 0.5f + 0.5f) * 255f), 0, 255);
                rgba[dst + 3] = (byte)Math.Clamp((int)MathF.Round(fracture * 255f), 0, 255);
            }
        }

        int mipLevels = 1;
        for (int s = Math.Min(w, h); s > 1; s >>= 1) mipLevels++;

        var boxes = new DataBox[mipLevels];
        var handles = new GCHandle[mipLevels];
        int curW = w, curH = h;
        byte[] cur = rgba;
        try
        {
            for (int level = 0; level < mipLevels; level++)
            {
                handles[level] = GCHandle.Alloc(cur, GCHandleType.Pinned);
                boxes[level] = new DataBox(handles[level].AddrOfPinnedObject(), curW * 4, 0);
                if (level + 1 < mipLevels)
                {
                    int nw = Math.Max(1, curW / 2), nh = Math.Max(1, curH / 2);
                    byte[] next = new byte[nw * nh * 4];
                    for (int y = 0; y < nh; y++)
                    for (int x = 0; x < nw; x++)
                    {
                        int i00 = ((y * 2) * curW + (x * 2)) * 4;
                        int i10 = ((y * 2) * curW + Math.Min(curW - 1, x * 2 + 1)) * 4;
                        int i01 = (Math.Min(curH - 1, y * 2 + 1) * curW + (x * 2)) * 4;
                        int i11 = (Math.Min(curH - 1, y * 2 + 1) * curW + Math.Min(curW - 1, x * 2 + 1)) * 4;
                        byte rAvg = (byte)((cur[i00] + cur[i10] + cur[i01] + cur[i11] + 2) >> 2);
                        byte aAvg = (byte)((cur[i00 + 3] + cur[i10 + 3] + cur[i01 + 3] + cur[i11 + 3] + 2) >> 2);
                        float nx = ((cur[i00 + 1] + cur[i10 + 1] + cur[i01 + 1] + cur[i11 + 1]) * (0.25f / 255f)) * 2f - 1f;
                        float ny = ((cur[i00 + 2] + cur[i10 + 2] + cur[i01 + 2] + cur[i11 + 2]) * (0.25f / 255f)) * 2f - 1f;
                        float nz = MathF.Sqrt(MathF.Max(0.05f, 1f - nx * nx - ny * ny));
                        float inv = 1f / MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                        int dst = (y * nw + x) * 4;
                        next[dst]     = rAvg;
                        next[dst + 1] = (byte)Math.Clamp((int)MathF.Round((nx * inv * 0.5f + 0.5f) * 255f), 0, 255);
                        next[dst + 2] = (byte)Math.Clamp((int)MathF.Round((ny * inv * 0.5f + 0.5f) * 255f), 0, 255);
                        next[dst + 3] = aAvg;
                    }
                    cur = next; curW = nw; curH = nh;
                }
            }
            using var tex = new Texture2D(dev, new Texture2DDescription
            {
                Width = w, Height = h, MipLevels = mipLevels, ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource
            }, boxes);
            return new ShaderResourceView(dev, tex);
        }
        finally
        {
            for (int i = 0; i < handles.Length; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
    }

    public void Dispose()
    {
        foreach (var cb in cbs) cb.Dispose();
        lmSrv?.Dispose(); lmRtv?.Dispose(); lmTex?.Dispose();
        rtv?.Dispose(); rtTex?.Dispose(); stagingTex?.Dispose();
        albedoSrv?.Dispose(); wrapLinearSampler?.Dispose(); clampPointSampler?.Dispose(); clampLinearSampler?.Dispose();
        chainCoverVs?.Dispose(); chainCoverPs?.Dispose(); airVs?.Dispose(); airPowderPs?.Dispose(); airClodsPs?.Dispose();
        chainLayout?.Dispose(); airLayout?.Dispose();
        flatVs?.Dispose(); flatPs?.Dispose(); flatLayout?.Dispose(); flatCb?.Dispose();
        lightMapVs?.Dispose(); lightMapPs?.Dispose(); lightMapCb?.Dispose();
        alphaBlend?.Dispose(); lightMapMultiplyBlend?.Dispose(); cullNone?.Dispose(); noDepth?.Dispose();
        ctx?.Dispose(); device?.Dispose();
    }
}

internal static class PngCodec
{
    public static (int Width, int Height, byte[] Rgba) ReadRgbaPng(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 33 || data[0] != 137 || data[1] != 80 || data[2] != 78 || data[3] != 71)
            throw new InvalidDataException("Not a PNG: " + path);
        int pos = 8;
        int w = 0, h = 0, bitDepth = 8, colorType = 6;
        using var idat = new MemoryStream();
        while (pos + 12 <= data.Length)
        {
            int len = ReadBE(data, pos);
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            int payload = pos + 8;
            if (type == "IHDR")
            {
                w = ReadBE(data, payload);
                h = ReadBE(data, payload + 4);
                bitDepth = data[payload + 8];
                colorType = data[payload + 9];
            }
            else if (type == "IDAT") idat.Write(data, payload, len);
            else if (type == "IEND") break;
            pos = payload + len + 4;
        }
        if (bitDepth != 8) throw new NotSupportedException($"PNG bitDepth={bitDepth}");
        int bpp = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => throw new NotSupportedException($"PNG colorType={colorType}") };
        idat.Position = 0;
        byte[] raw = new byte[h * (1 + w * bpp)];
        using (var zs = new ZLibStream(idat, CompressionMode.Decompress))
        {
            int readTotal = 0;
            while (readTotal < raw.Length)
            {
                int r = zs.Read(raw, readTotal, raw.Length - readTotal);
                if (r <= 0) break;
                readTotal += r;
            }
        }
        int stride = w * bpp;
        byte[] recon = new byte[h * stride];
        for (int y = 0; y < h; y++)
        {
            byte filter = raw[y * (stride + 1)];
            int srcRow = y * (stride + 1) + 1;
            int dstRow = y * stride;
            for (int x = 0; x < stride; x++)
            {
                byte f = raw[srcRow + x];
                byte a = x >= bpp ? recon[dstRow + x - bpp] : (byte)0;
                byte b = y > 0 ? recon[dstRow - stride + x] : (byte)0;
                byte c = (x >= bpp && y > 0) ? recon[dstRow - stride + x - bpp] : (byte)0;
                recon[dstRow + x] = filter switch
                {
                    0 => f,
                    1 => (byte)(f + a),
                    2 => (byte)(f + b),
                    3 => (byte)(f + ((a + b) >> 1)),
                    4 => (byte)(f + Paeth(a, b, c)),
                    _ => f
                };
            }
        }
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int d = i * 4, s = i * bpp;
            if (colorType == 0) { rgba[d] = rgba[d + 1] = rgba[d + 2] = recon[s]; rgba[d + 3] = 255; }
            else if (colorType == 2) { rgba[d] = recon[s]; rgba[d + 1] = recon[s + 1]; rgba[d + 2] = recon[s + 2]; rgba[d + 3] = 255; }
            else if (colorType == 4) { rgba[d] = rgba[d + 1] = rgba[d + 2] = recon[s]; rgba[d + 3] = recon[s + 1]; }
            else { rgba[d] = recon[s]; rgba[d + 1] = recon[s + 1]; rgba[d + 2] = recon[s + 2]; rgba[d + 3] = recon[s + 3]; }
        }
        return (w, h, rgba);
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
    }

    private static int ReadBE(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    public static void WriteRgbaPng(string path, int w, int h, byte[] rgba)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        byte[] ihdr = new byte[13];
        WriteBE(ihdr, 0, w); WriteBE(ihdr, 4, h);
        ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(fs, "IHDR", ihdr);
        byte[] raw = new byte[h * (1 + w * 4)];
        for (int y = 0; y < h; y++)
        {
            raw[y * (1 + w * 4)] = 0;
            System.Buffer.BlockCopy(rgba, y * w * 4, raw, y * (1 + w * 4) + 1, w * 4);
        }
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(raw, 0, raw.Length);
        WriteChunk(fs, "IDAT", ms.ToArray());
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteBE(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] len = new byte[4]; WriteBE(len, 0, data.Length); s.Write(len);
        byte[] tag = System.Text.Encoding.ASCII.GetBytes(type); s.Write(tag);
        if (data.Length > 0) s.Write(data);
        uint crc = Crc32(tag, data);
        byte[] cb = new byte[4]; WriteBE(cb, 0, (int)crc); s.Write(cb);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint c = 0xFFFFFFFFu;
        void Feed(byte[] buf)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                c ^= buf[i];
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : (c >> 1);
            }
        }
        Feed(a); Feed(b);
        return c ^ 0xFFFFFFFFu;
    }
}
