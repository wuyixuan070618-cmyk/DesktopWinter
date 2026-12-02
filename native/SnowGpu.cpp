#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <dcomp.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <memory>
#include <cstring>
#include <cstdio>
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
struct Instance { float x,y,w,h,angle,alpha,sprite,padding,left,top,right,bottom; };
static_assert(sizeof(Instance)==48);
static constexpr UINT InitialAirCapacity=4500, InitialSettledCapacity=31500;
static const wchar_t* ClassName=L"DesktopWinterGpuOverlay";
static LRESULT CALLBACK OverlayProc(HWND h,UINT m,WPARAM w,LPARAM l){
 if(m==WM_NCHITTEST)return HTTRANSPARENT;
 if(m==WM_MOUSEACTIVATE)return MA_NOACTIVATE;
 if(m==WM_ERASEBKGND)return 1;
 return DefWindowProcW(h,m,w,l);
}
struct Renderer {
 HWND hwnd=nullptr;
 ComPtr<ID3D11Device> device; ComPtr<ID3D11DeviceContext> ctx;
 ComPtr<IDXGISwapChain1> swap; ComPtr<ID3D11RenderTargetView> rtv;
 ComPtr<IDCompositionDevice> comp; ComPtr<IDCompositionTarget> target; ComPtr<IDCompositionVisual> visual;
 ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> ps; ComPtr<ID3D11InputLayout> layout;
 ComPtr<ID3D11Buffer> instances, settled, constants; ComPtr<ID3D11ShaderResourceView> texture;
 ComPtr<ID3D11SamplerState> sampler; ComPtr<ID3D11BlendState> blend; ComPtr<ID3D11RasterizerState> raster;
 UINT width=0,height=0,settledCount=0;
 UINT airCapacity=InitialAirCapacity, settledCapacity=InitialSettledCapacity;
 HANDLE frameReady=nullptr;
 ~Renderer(){if(frameReady)CloseHandle(frameReady);if(hwnd){ShowWindow(hwnd,SW_HIDE);} if(ctx){ctx->ClearState();ctx->Flush();}if(target){target->SetRoot(nullptr);if(comp)comp->Commit();}if(hwnd)DestroyWindow(hwnd);}
};
static const char* shader=R"HLSL(
cbuffer Screen:register(b0){float2 dimensions;float2 unused;};
Texture2DArray<float4> flakes:register(t0);SamplerState samp:register(s0);
struct VOut {float4 pos:SV_POSITION;float2 uv:TEXCOORD0;nointerpolation float layer:TEXCOORD1;nointerpolation float alpha:TEXCOORD2;float4 clip:SV_ClipDistance0;};
VOut VS(float4 a:INSTANCE0,float4 b:INSTANCE1,float4 clipRect:INSTANCE2,uint id:SV_VertexID){
 float2 uv=float2(id&1,id>>1);
 // Triangle strip: 00,10,01,11.
 float2 p;
 if(b.z<0) p=float2(a.x+(uv.x-.5)*a.z,a.y-(1-uv.y)*lerp(b.x,b.w,uv.x));
 else {
  float2 q=uv-.5;float s,c;sincos(b.x,s,c);
  p=a.xy+a.zw*float2(c*q.x-s*q.y,s*q.x+c*q.y);
 }
 VOut o;o.pos=float4(p.x/dimensions.x*2-1,1-p.y/dimensions.y*2,0,1);o.uv=uv;o.layer=b.z;o.alpha=b.y;o.clip=float4(p-clipRect.xy,clipRect.zw-p);return o;
}
float4 PS(VOut i):SV_TARGET{
 if(i.layer<0) return float4(lerp(float3(.98,.99,1),float3(.855,.906,.949),i.uv.y)*i.alpha,i.alpha);
 return flakes.Sample(samp,float3(i.uv,i.layer))*i.alpha;
}
)HLSL";
#define TRY(expr) do {HRESULT hr_=(expr);if(FAILED(hr_))return hr_;}while(0)
static HRESULT Initialize(Renderer& r,int w,int h,const unsigned char* pixels){
 r.width=w;r.height=h;
 WNDCLASSW wc={};wc.lpfnWndProc=OverlayProc;wc.hInstance=GetModuleHandleW(nullptr);wc.lpszClassName=ClassName;
 if(!RegisterClassW(&wc)&&GetLastError()!=ERROR_CLASS_ALREADY_EXISTS)return HRESULT_FROM_WIN32(GetLastError());
 r.hwnd=CreateWindowExW(WS_EX_TOPMOST|WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE|WS_EX_TRANSPARENT|WS_EX_LAYERED|WS_EX_NOREDIRECTIONBITMAP,ClassName,L"Desktop Winter GPU",WS_POPUP,0,0,w,h,nullptr,nullptr,wc.hInstance,nullptr);
 if(!r.hwnd)return HRESULT_FROM_WIN32(GetLastError());
 // Layered + transparent makes mouse hit testing pass through across processes.
 if(!SetLayeredWindowAttributes(r.hwnd,0,255,LWA_ALPHA))return HRESULT_FROM_WIN32(GetLastError());
 D3D_FEATURE_LEVEL feature;D3D_FEATURE_LEVEL requested[]={D3D_FEATURE_LEVEL_11_0};
 TRY(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,requested,1,D3D11_SDK_VERSION,&r.device,&feature,&r.ctx));
 ComPtr<IDXGIDevice> dx;TRY(r.device.As(&dx));ComPtr<IDXGIDevice1> dx1; if(SUCCEEDED(dx.As(&dx1)))dx1->SetMaximumFrameLatency(1);
 ComPtr<IDXGIAdapter> adapter;TRY(dx->GetAdapter(&adapter));ComPtr<IDXGIFactory2> factory;TRY(adapter->GetParent(IID_PPV_ARGS(&factory)));
 DXGI_SWAP_CHAIN_DESC1 sd={};sd.Width=w;sd.Height=h;sd.Format=DXGI_FORMAT_B8G8R8A8_UNORM;sd.SampleDesc.Count=1;sd.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;sd.BufferCount=2;sd.Scaling=DXGI_SCALING_STRETCH;sd.SwapEffect=DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;sd.AlphaMode=DXGI_ALPHA_MODE_PREMULTIPLIED;sd.Flags=DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
 TRY(factory->CreateSwapChainForComposition(r.device.Get(),&sd,nullptr,&r.swap));
 ComPtr<IDXGISwapChain2> swap2;TRY(r.swap.As(&swap2));TRY(swap2->SetMaximumFrameLatency(1));
 r.frameReady=swap2->GetFrameLatencyWaitableObject();if(!r.frameReady)return E_FAIL;
 ComPtr<ID3D11Texture2D> back;TRY(r.swap->GetBuffer(0,IID_PPV_ARGS(&back)));TRY(r.device->CreateRenderTargetView(back.Get(),nullptr,&r.rtv));
 TRY(DCompositionCreateDevice(dx.Get(),IID_PPV_ARGS(&r.comp)));TRY(r.comp->CreateTargetForHwnd(r.hwnd,TRUE,&r.target));TRY(r.comp->CreateVisual(&r.visual));TRY(r.visual->SetContent(r.swap.Get()));TRY(r.target->SetRoot(r.visual.Get()));TRY(r.comp->Commit());
 ComPtr<ID3DBlob> v,p,err;HRESULT hr=D3DCompile(shader,strlen(shader),"SnowShader",nullptr,nullptr,"VS","vs_5_0",D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&v,&err);if(FAILED(hr)){if(err)OutputDebugStringA((char*)err->GetBufferPointer());return hr;}err.Reset();
 hr=D3DCompile(shader,strlen(shader),"SnowShader",nullptr,nullptr,"PS","ps_5_0",D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&p,&err);if(FAILED(hr)){if(err)OutputDebugStringA((char*)err->GetBufferPointer());return hr;}
 TRY(r.device->CreateVertexShader(v->GetBufferPointer(),v->GetBufferSize(),nullptr,&r.vs));TRY(r.device->CreatePixelShader(p->GetBufferPointer(),p->GetBufferSize(),nullptr,&r.ps));
 D3D11_INPUT_ELEMENT_DESC elems[]={{"INSTANCE",0,DXGI_FORMAT_R32G32B32A32_FLOAT,0,0,D3D11_INPUT_PER_INSTANCE_DATA,1},{"INSTANCE",1,DXGI_FORMAT_R32G32B32A32_FLOAT,0,16,D3D11_INPUT_PER_INSTANCE_DATA,1},{"INSTANCE",2,DXGI_FORMAT_R32G32B32A32_FLOAT,0,32,D3D11_INPUT_PER_INSTANCE_DATA,1}};
 TRY(r.device->CreateInputLayout(elems,3,v->GetBufferPointer(),v->GetBufferSize(),&r.layout));
 D3D11_BUFFER_DESC bd={};bd.ByteWidth=r.airCapacity*sizeof(Instance);bd.Usage=D3D11_USAGE_DYNAMIC;bd.BindFlags=D3D11_BIND_VERTEX_BUFFER;bd.CPUAccessFlags=D3D11_CPU_ACCESS_WRITE;TRY(r.device->CreateBuffer(&bd,nullptr,&r.instances));
 bd.ByteWidth=r.settledCapacity*sizeof(Instance);TRY(r.device->CreateBuffer(&bd,nullptr,&r.settled));
 bd={};bd.ByteWidth=16;bd.Usage=D3D11_USAGE_DEFAULT;bd.BindFlags=D3D11_BIND_CONSTANT_BUFFER;float dims[]={float(w),float(h),0,0};D3D11_SUBRESOURCE_DATA init={};init.pSysMem=dims;TRY(r.device->CreateBuffer(&bd,&init,&r.constants));
 D3D11_TEXTURE2D_DESC td={};td.Width=64;td.Height=64;td.MipLevels=7;td.ArraySize=48;td.Format=DXGI_FORMAT_B8G8R8A8_UNORM;td.SampleDesc.Count=1;td.Usage=D3D11_USAGE_DEFAULT;td.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET;td.MiscFlags=D3D11_RESOURCE_MISC_GENERATE_MIPS;
 ComPtr<ID3D11Texture2D> tex;TRY(r.device->CreateTexture2D(&td,nullptr,&tex));for(UINT i=0;i<48;i++)r.ctx->UpdateSubresource(tex.Get(),D3D11CalcSubresource(0,i,7),nullptr,pixels+i*64*64*4,64*4,0);
 TRY(r.device->CreateShaderResourceView(tex.Get(),nullptr,&r.texture));r.ctx->GenerateMips(r.texture.Get());
 D3D11_SAMPLER_DESC sm={};sm.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR;sm.AddressU=sm.AddressV=sm.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP;sm.ComparisonFunc=D3D11_COMPARISON_NEVER;sm.MaxLOD=D3D11_FLOAT32_MAX;TRY(r.device->CreateSamplerState(&sm,&r.sampler));
 D3D11_BLEND_DESC bl={};auto& rt=bl.RenderTarget[0];rt.BlendEnable=TRUE;rt.SrcBlend=D3D11_BLEND_ONE;rt.DestBlend=D3D11_BLEND_INV_SRC_ALPHA;rt.BlendOp=D3D11_BLEND_OP_ADD;rt.SrcBlendAlpha=D3D11_BLEND_ONE;rt.DestBlendAlpha=D3D11_BLEND_INV_SRC_ALPHA;rt.BlendOpAlpha=D3D11_BLEND_OP_ADD;rt.RenderTargetWriteMask=D3D11_COLOR_WRITE_ENABLE_ALL;TRY(r.device->CreateBlendState(&bl,&r.blend));
 D3D11_RASTERIZER_DESC rs={};rs.FillMode=D3D11_FILL_SOLID;rs.CullMode=D3D11_CULL_NONE;rs.DepthClipEnable=TRUE;TRY(r.device->CreateRasterizerState(&rs,&r.raster));
 // This private immediate context keeps its shader and raster state across frames.
 D3D11_VIEWPORT viewport={0,0,float(w),float(h),0,1};
 r.ctx->RSSetViewports(1,&viewport);
 r.ctx->RSSetState(r.raster.Get());
 r.ctx->OMSetBlendState(r.blend.Get(),nullptr,0xffffffff);
 r.ctx->IASetInputLayout(r.layout.Get());
 r.ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
 r.ctx->VSSetShader(r.vs.Get(),nullptr,0);
 auto screen=r.constants.Get();r.ctx->VSSetConstantBuffers(0,1,&screen);
 r.ctx->PSSetShader(r.ps.Get(),nullptr,0);
 auto spriteTexture=r.texture.Get();r.ctx->PSSetShaderResources(0,1,&spriteTexture);
 auto spriteSampler=r.sampler.Get();r.ctx->PSSetSamplers(0,1,&spriteSampler);
 return S_OK;
}
API int __cdecl SnowCreate(int w,int h,const unsigned char* pixels,void** result,HWND* hwnd){
 if(!result||!hwnd||!pixels||w<=0||h<=0)return E_INVALIDARG;*result=nullptr;*hwnd=nullptr;
 try{auto r=std::make_unique<Renderer>();HRESULT hr=Initialize(*r,w,h,pixels);if(FAILED(hr))return hr;*hwnd=r->hwnd;*result=r.release();return S_OK;}catch(...){return E_OUTOFMEMORY;}
}
API int __cdecl SnowReady(Renderer* r){
 return r&&WaitForSingleObject(r->frameReady,0)==WAIT_OBJECT_0;
}
static HRESULT Upload(Renderer& r,ComPtr<ID3D11Buffer>& buffer,UINT& capacity,const Instance* data,UINT count){
 if(!count)return S_OK;
 if(!data||count>1000000)return E_INVALIDARG;
 if(count>capacity){
  UINT newCapacity=count>capacity*2?count:capacity*2;
  D3D11_BUFFER_DESC desc={};buffer->GetDesc(&desc);
  desc.ByteWidth=newCapacity*sizeof(Instance);
  ComPtr<ID3D11Buffer> larger;
  TRY(r.device->CreateBuffer(&desc,nullptr,&larger));
  buffer.Swap(larger);
  capacity=newCapacity;
 }
 D3D11_MAPPED_SUBRESOURCE mapped={};
 TRY(r.ctx->Map(buffer.Get(),0,D3D11_MAP_WRITE_DISCARD,0,&mapped));
 memcpy(mapped.pData,data,count*sizeof(Instance));
 r.ctx->Unmap(buffer.Get(),0);
 return S_OK;
}
API int __cdecl SnowSettle(Renderer* r,const Instance* data,int count){
 if(!r||count<0)return E_INVALIDARG;
 TRY(Upload(*r,r->settled,r->settledCapacity,data,count));
 r->settledCount=count;
 return S_OK;
}
API int __cdecl SnowDraw(Renderer* r,const Instance* data,int count){
 if(!r||count<0)return E_INVALIDARG;
 auto c=r->ctx.Get();TRY(Upload(*r,r->instances,r->airCapacity,data,count));
 float clear[4]={};auto rt=r->rtv.Get();c->OMSetRenderTargets(1,&rt,nullptr);c->ClearRenderTargetView(rt,clear);
 UINT stride=sizeof(Instance),offset=0;
 if(r->settledCount){auto vb=r->settled.Get();c->IASetVertexBuffers(0,1,&vb,&stride,&offset);c->DrawInstanced(4,r->settledCount,0,0);}
 if(count){auto vb=r->instances.Get();c->IASetVertexBuffers(0,1,&vb,&stride,&offset);c->DrawInstanced(4,count,0,0);}
 HRESULT hr=r->swap->Present(0,DXGI_PRESENT_DO_NOT_WAIT);return hr==DXGI_ERROR_WAS_STILL_DRAWING?1:hr;
}
API void __cdecl SnowShow(Renderer* r,int visible){if(r)ShowWindow(r->hwnd,visible?SW_SHOWNOACTIVATE:SW_HIDE);}
API int __cdecl SnowVisible(Renderer* r){return r&&IsWindowVisible(r->hwnd);}
API void __cdecl SnowDestroy(Renderer* r){delete r;}
