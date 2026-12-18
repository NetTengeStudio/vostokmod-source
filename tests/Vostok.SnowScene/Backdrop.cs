using System;
using System.IO;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace VostokSnowVerify;

internal sealed partial class Dx11VostokRenderer
{
    // One final isolated A/B test. The compiled skylight passes share neither
    // constants nor parameter indices with the snow shader.
    internal byte[] Underlay(int width,int height,byte[] scene,byte[] material,byte[] illumination,byte[] sky)
    {
        var oldBuffers=cbs.ToArray();
        var oldNames=paramNames.ToArray();
        var oldTechniques=new System.Collections.Generic.Dictionary<string,(MgfxShaderInfo,MgfxShaderInfo)>(techniques);
        cbs.Clear(); paramNames.Clear(); techniques.Clear();
        try
        {
            ParseMgfx8(File.ReadAllBytes("Shaders/skylight_dx11.mgfxo"));
            using var primary=Texture(scene);
            using var damage=Texture(new byte[scene.Length]);
            using var texture=Texture(sky);
            using var lamps=Texture(illumination);
            using var masks=Texture(material);
            var vertices=new float[]{-1,1,0,0, 1,1,1,0, -1,-1,0,1, 1,-1,1,1};
            using var vb=Buffer.Create(device,BindFlags.VertexBuffer,vertices);
            var desc=new BlendStateDescription();
            desc.RenderTarget[0]=new RenderTargetBlendDescription
            {
                IsBlendEnabled=true,SourceBlend=BlendOption.InverseDestinationAlpha,DestinationBlend=BlendOption.One,
                BlendOperation=BlendOperation.Add,SourceAlphaBlend=BlendOption.One,DestinationAlphaBlend=BlendOption.Zero,
                AlphaBlendOperation=BlendOperation.Add,RenderTargetWriteMask=ColorWriteMaskFlags.All
            };
            using var behind=new BlendState(device,desc);
            BeginTarget(width,height,new Color4(0,0,0,0));
            Draw("SceneAlpha",primary,damage,null);
            Draw("BackdropUnderlay",texture,lamps,behind);
            return ReadPixels();

            void Draw(string name,ShaderResourceView src,ShaderResourceView native,BlendState blend)
            {
                var (vs,ps)=techniques[name];
                using var vertex=new VertexShader(device,vs.Bytecode);
                using var pixel=new PixelShader(device,ps.Bytecode);
                using var layout=new InputLayout(device,vs.Bytecode,new[]{
                    new InputElement("POSITION",0,Format.R32G32_Float,0,0),
                    new InputElement("TEXCOORD",0,Format.R32G32_Float,8,0)});
                BindTechniqueCbs(vs,ps,cb=>{
                    cb.SetVector4("SkyU",new Vector4(1,0,0,0));
                    cb.SetVector4("SkyV",new Vector4(0,1,0,0));
                });
                ctx.InputAssembler.InputLayout=layout;
                ctx.InputAssembler.PrimitiveTopology=PrimitiveTopology.TriangleStrip;
                ctx.InputAssembler.SetVertexBuffers(0,new VertexBufferBinding(vb,16,0));
                ctx.VertexShader.Set(vertex);
                ctx.PixelShader.Set(pixel);
                foreach(var (slot,sample,index,_) in ps.Samplers)
                {
                    ctx.PixelShader.SetShaderResource(slot,paramNames[index] switch
                    {
                        "InputTexture"=>src, "Lamps"=>native, "Materials"=>masks,
                        _=>throw new InvalidDataException(paramNames[index])
                    });
                    ctx.PixelShader.SetSampler(sample,clampLinearSampler);
                }
                ctx.OutputMerger.SetBlendState(blend);
                ctx.OutputMerger.SetDepthStencilState(noDepth);
                ctx.Rasterizer.State=cullNone;
                ctx.Draw(4,0);
                ctx.PixelShader.SetShaderResources(0,(ShaderResourceView)null,null,null,null);
            }
        }
        finally
        {
            foreach(var b in cbs) b.Dispose();
            cbs.Clear(); cbs.AddRange(oldBuffers);
            paramNames.Clear(); paramNames.AddRange(oldNames);
            techniques.Clear();
            foreach(var pair in oldTechniques) techniques.Add(pair.Key,pair.Value);
        }

        ShaderResourceView Texture(byte[] bytes)
        {
            var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
            try
            {
                using var tex=new Texture2D(device,new Texture2DDescription
                {
                    Width=width,Height=height,MipLevels=1,ArraySize=1,Format=Format.R8G8B8A8_UNorm,
                    SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Immutable,BindFlags=BindFlags.ShaderResource
                },new[]{new DataBox(pin.AddrOfPinnedObject(),width*4,0)});
                return new ShaderResourceView(device,tex);
            }
            finally { pin.Free(); }
        }
    }
}
