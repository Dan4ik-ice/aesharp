using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MotionStudio.Rendering;

/// <summary>
/// Reusable pool of 3 intermediate BGRA8888 GPU textures (Ping, Pong, Aux), each bound with both
/// RenderTargetView and ShaderResourceView for zero-allocation multi-pass effect chaining.
/// Reallocated ONLY when target viewport dimensions change.
/// </summary>
internal sealed class D3D11EffectPingPongPool : IDisposable
{
    internal sealed class GpuEffectSurface : IDisposable
    {
        public ID3D11Texture2D Texture { get; }
        public ID3D11RenderTargetView Rtv { get; }
        public ID3D11ShaderResourceView Srv { get; }

        public GpuEffectSurface(ID3D11Texture2D texture, ID3D11RenderTargetView rtv, ID3D11ShaderResourceView srv)
        {
            Texture = texture;
            Rtv = rtv;
            Srv = srv;
        }

        public void Dispose()
        {
            Srv.Dispose();
            Rtv.Dispose();
            Texture.Dispose();
        }
    }

    public GpuEffectSurface? Ping { get; private set; }
    public GpuEffectSurface? Pong { get; private set; }
    public GpuEffectSurface? Aux { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public bool EnsureSize(ID3D11Device device, int width, int height)
    {
        var w = Math.Clamp(width, 16, 4096);
        var h = Math.Clamp(height, 16, 4096);

        if (Ping is not null && Pong is not null && Aux is not null && Width == w && Height == h)
        {
            return true;
        }

        Release();

        try
        {
            Ping = CreateSurface(device, w, h);
            Pong = CreateSurface(device, w, h);
            Aux = CreateSurface(device, w, h);
            Width = w;
            Height = h;
            return true;
        }
        catch
        {
            Release();
            return false;
        }
    }

    private static GpuEffectSurface CreateSurface(ID3D11Device device, int width, int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        var tex = device.CreateTexture2D(desc);
        try
        {
            var rtv = device.CreateRenderTargetView(tex);
            try
            {
                var srv = device.CreateShaderResourceView(tex);
                return new GpuEffectSurface(tex, rtv, srv);
            }
            catch
            {
                rtv.Dispose();
                throw;
            }
        }
        catch
        {
            tex.Dispose();
            throw;
        }
    }

    public void Release()
    {
        Aux?.Dispose();
        Aux = null;
        Pong?.Dispose();
        Pong = null;
        Ping?.Dispose();
        Ping = null;
        Width = 0;
        Height = 0;
    }

    public void Dispose()
    {
        Release();
    }
}
