"""Offline Vulkan probes of production HLSL using controlled, constant texels.
Usage: python3 optics.py [path/to/Shaders]. Requires glslangValidator and
the Python vulkan package. This does not produce MGFX or run DrawMap.
"""
import re
import struct
import subprocess
import sys
import tempfile
from pathlib import Path
import vulkan as vk

shaders = Path(sys.argv[1]) if len(sys.argv)>1 else Path(__file__).resolve().parents[2]/'Shaders'

def compile_stage(src, stage, entry='main', gl=0):
    with tempfile.TemporaryDirectory() as d:
        path = Path(d)/'input.hlsl'
        path.write_text(src, encoding='utf8')
        out = Path(d)/'output.spv'
        subprocess.run(['glslangValidator','--quiet','-D',f'-DOPENGL={gl}','-S',stage,'-V',
                        '--hlsl-dx9-compatible','--auto-map-bindings','--auto-map-locations',
                        '-e',entry,'-o',str(out),str(path)],check=True)
        return out.read_bytes()

def check_shader(name):
    src = (shaders/name).read_text(encoding='utf-8-sig')
    hlsl = src.split('technique ')[0]
    hlsl = re.sub(r'^texture .*?;$','',hlsl,flags=re.M)
    hlsl = re.sub(r'sampler (\w+) : (register\(s\d\)) = sampler_state \{.*?\};',
                  r'sampler2D \1 : \2;',hlsl,flags=re.S)
    stages = set(re.findall(r'(Vertex|Pixel)Shader = compile \w+ (\w+)\(',src))
    assert stages
    for gl in (0,1):
        for kind,entry in sorted(stages):
            compile_stage(hlsl, 'vert' if kind=='Vertex' else 'frag', entry, gl)
    print(f'{name}: {len(stages)} entries x 2 preprocessor branches compiled to SPIR-V')
    return hlsl

def compute(code):
    # One dispatch, one storage buffer. No display, game process or GPU assets.
    instance = vk.vkCreateInstance(vk.VkInstanceCreateInfo(),None)
    gpu = vk.vkEnumeratePhysicalDevices(instance)[0]
    print(vk.vkGetPhysicalDeviceProperties(gpu).deviceName)
    family = next(i for i,f in enumerate(vk.vkGetPhysicalDeviceQueueFamilyProperties(gpu))
                  if f.queueFlags & vk.VK_QUEUE_COMPUTE_BIT)
    qc = vk.VkDeviceQueueCreateInfo(queueFamilyIndex=family,queueCount=1,pQueuePriorities=[1.0])
    device = vk.vkCreateDevice(gpu,vk.VkDeviceCreateInfo(queueCreateInfoCount=1,pQueueCreateInfos=[qc]),None)
    queue = vk.vkGetDeviceQueue(device,family,0)
    size=224
    buf = vk.vkCreateBuffer(device,vk.VkBufferCreateInfo(size=size,usage=vk.VK_BUFFER_USAGE_STORAGE_BUFFER_BIT),None)
    req = vk.vkGetBufferMemoryRequirements(device,buf)
    flags = vk.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | vk.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT
    props = vk.vkGetPhysicalDeviceMemoryProperties(gpu)
    idx = next(i for i in range(props.memoryTypeCount)
               if req.memoryTypeBits & (1<<i) and props.memoryTypes[i].propertyFlags & flags == flags)
    mem = vk.vkAllocateMemory(device,vk.VkMemoryAllocateInfo(allocationSize=req.size,memoryTypeIndex=idx),None)
    vk.vkBindBufferMemory(device,buf,mem,0)
    kind = vk.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER
    stage = vk.VK_SHADER_STAGE_COMPUTE_BIT
    binding = vk.VkDescriptorSetLayoutBinding(binding=0,descriptorType=kind,descriptorCount=1,stageFlags=stage)
    layout = vk.vkCreateDescriptorSetLayout(device,vk.VkDescriptorSetLayoutCreateInfo(bindingCount=1,pBindings=[binding]),None)
    pl = vk.vkCreatePipelineLayout(device,vk.VkPipelineLayoutCreateInfo(setLayoutCount=1,pSetLayouts=[layout]),None)
    module = vk.vkCreateShaderModule(device,vk.VkShaderModuleCreateInfo(codeSize=len(code),pCode=code),None)
    shader = vk.VkPipelineShaderStageCreateInfo(stage=stage,module=module,pName='main')
    ci = vk.VkComputePipelineCreateInfo(stage=shader,layout=pl)
    pipeline = vk.vkCreateComputePipelines(device,vk.VK_NULL_HANDLE,1,[ci],None)[0]
    poolsize = vk.VkDescriptorPoolSize(type=kind,descriptorCount=1)
    pool = vk.vkCreateDescriptorPool(device,vk.VkDescriptorPoolCreateInfo(maxSets=1,poolSizeCount=1,pPoolSizes=[poolsize]),None)
    desc = vk.vkAllocateDescriptorSets(device,vk.VkDescriptorSetAllocateInfo(descriptorPool=pool,descriptorSetCount=1,pSetLayouts=[layout]))[0]
    info = vk.VkDescriptorBufferInfo(buffer=buf,offset=0,range=size)
    write = vk.VkWriteDescriptorSet(dstSet=desc,dstBinding=0,descriptorType=kind,descriptorCount=1,pBufferInfo=[info])
    vk.vkUpdateDescriptorSets(device,1,[write],0,None)
    cp = vk.vkCreateCommandPool(device,vk.VkCommandPoolCreateInfo(queueFamilyIndex=family),None)
    cmd = vk.vkAllocateCommandBuffers(device,vk.VkCommandBufferAllocateInfo(commandPool=cp,commandBufferCount=1))[0]
    vk.vkBeginCommandBuffer(cmd,vk.VkCommandBufferBeginInfo())
    vk.vkCmdBindPipeline(cmd,vk.VK_PIPELINE_BIND_POINT_COMPUTE,pipeline)
    vk.vkCmdBindDescriptorSets(cmd,vk.VK_PIPELINE_BIND_POINT_COMPUTE,pl,0,1,[desc],0,None)
    vk.vkCmdDispatch(cmd,1,1,1)
    vk.vkEndCommandBuffer(cmd)
    vk.vkQueueSubmit(queue,1,[vk.VkSubmitInfo(commandBufferCount=1,pCommandBuffers=[cmd])],vk.VK_NULL_HANDLE)
    vk.vkQueueWaitIdle(queue)
    values=struct.unpack('56f',vk.vkMapMemory(device,mem,0,size,0))
    vk.vkUnmapMemory(device,mem)
    for fn,obj in [(vk.vkDestroyCommandPool,cp),(vk.vkDestroyDescriptorPool,pool),(vk.vkDestroyPipeline,pipeline),
                   (vk.vkDestroyShaderModule,module),(vk.vkDestroyPipelineLayout,pl),(vk.vkDestroyDescriptorSetLayout,layout),
                   (vk.vkDestroyBuffer,buf),(vk.vkFreeMemory,mem)]:
        fn(device,obj,None)
    vk.vkDestroyDevice(device,None)
    vk.vkDestroyInstance(instance,None)
    return values

sky = check_shader('skylight.fx')
weather = check_shader('weather.fx').replace('IncidentScreen', 'LightScreen')
# Keep the original fragment functions. The controlled texture reads let us
# change room metadata separately from geometry and visibility.
src = '''
static float4 Image, Surface, Visible, Native, Local;
static float4 SkyU, SkyV, ZoneBounds, StationX, StationY;
static float3 Sky, Sun, Moon, RoomAmbient, NativeClear;
static float2 DisplayRange, GroundAxis;
struct Varying {float4 p; float2 uv;};
#define tex2D(s,uv) (s)
#define tex2Dlod(s,uv) (s)
''' + sky[sky.index('float3 EncodeLightMap('):] + '''
static float4 SceneSampler, TextureSampler, GustSampler, AirSampler, WindSampler;
static float4 CameraBasis, ZoneWindow, LightScreen, CameraSettings, ParticleTint, MaskBounds;
static float4 FieldExtent, FlakeProfile, GustBounds, FogSettings, WindSettings, WeatherPhase;
static float4 SnowSettings, Crystals, FogColor;
static float2 WeatherCycle;
static float MaterialPass;
struct Output { float2 Uv; };
''' + weather[weather.index('float2 MapUV('):weather.index('struct Grain')] + weather[weather.index('float4 Potential('):] + '''
RWStructuredBuffer<float4> result : register(u0);
[numthreads(1,1,1)]
void main() {
    SkyU=0; SkyV=0; GroundAxis=0; ZoneBounds=0; StationX=0; StationY=0;
    Sky=.4; Sun=.35; Moon=0; NativeClear=0; Native=0; Local=0;
    MaterialPass=0; CameraSettings=0; ParticleTint=0; MaskBounds=0;
    FieldExtent=1; FlakeProfile=0; GustBounds=0; AirSampler=0;
    WindSettings=0; WeatherPhase=0; SnowSettings=0; Crystals=0; WeatherCycle=0;
    Varying v=(Varying)0; v.uv=.5;
    Image=float4(.65,.75,.9,1);
    Visible=float4(1,0,0,1);
    Surface=float4(0,0,1,0);
    result[0]=BackgroundPS(v);
    Surface.g=1;
    result[1]=BackgroundPS(v);
    Visible=0; Surface.b=0;
    result[2]=BackgroundPS(v);
    DisplayRange=float2(.28,.485); Image=0; RoomAmbient=0;
    result[3]=ResolvePS(v);
    Local=float4(999,0,0,0);
    result[4]=ResolvePS(v);
    Output o; o.Uv=float2(.75,.5);
    LightScreen=float4(1,1,2,1); SceneSampler=1; TextureSampler=0;
    WindSampler=.5; GustSampler=.5; FogColor=1;
    FogSettings=float4(.12,0,0,1.3);
    CameraBasis=float4(40,0,0,-20);
    ZoneWindow=float4(-20,-20,9.9999,20);
    result[5]=PS(o);
    ZoneWindow.z=10.0001;
    result[6]=PS(o);
    ZoneWindow.z=20; TextureSampler=1; SceneSampler.a=0;
    result[7]=PS(o);
    SceneSampler=float4(1,.5,.25,1);
    result[8]=PS(o);
    MaterialPass=1;
    result[9]=PS(o);
    Local=0; Surface=0; Image=float4(1,0,0,1);
    result[10]=ResolvePS(v);
    Surface.g=1;
    result[11]=ResolvePS(v);
    Surface.g=0; Visible=float4(0,0,0,.4);
    Image=float4(.65,.75,.9,1);
    result[12]=BackgroundPS(v);
    Surface.b=1; Image=0;
    result[13]=ResolvePS(v);
}
'''
values = compute(compile_stage(src,'comp'))
a,b,sealed,black,hot,outside,inside,closed = (values[i:i+4] for i in range(0,32,4))
lit,mask,openair,hull,bounce,shadow = (values[i:i+4] for i in range(32,56,4))
checks = [
    (lit[3]>.5 and abs(lit[1]/lit[0]-.5)<.001, 'open fog keeps hue', *lit),
    (mask[3]==lit[3] and max(mask[:3])==0, 'black bloom input with same extinction',mask[3]),
    (openair==hull and openair[3]==1, 'fully open receiver with/without hull',openair,hull),
    (bounce==sealed, 'indirect light alone cannot open a view',bounce[0]),
    (shadow[3]==0,'isolated zenith bit without ballistic path',shadow[3]),
    (a==b and a[0]>.6,'room flag with unchanged aperture',a[0],b[0]),
    (max(sealed[:3])<.08,'sealed background',max(sealed[:3])),
    (max(black)==0,'closed receiver without lights',max(black)),
    (.48<hot[0]<=.48501 and hot[1]==hot[2]==0,'lamp shoulder',hot[0]),
    (abs(inside[3]-outside[3])<.001,'zone edge fog alpha',outside[3],inside[3]),
    (closed[3]==0,'sealed air fog alpha',closed[3])]
for ok,*msg in checks: print('PASS' if ok else 'FAIL', *msg)
sys.exit(int(not all(c[0] for c in checks)))
