using Valve.VR;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NemuNemu;

sealed class SteamVrTexture : IDisposable
{
    readonly ID3D11Device _device;
    readonly ID3D11DeviceContext _context;
    readonly ID3D11Texture2D _texture;
    readonly uint _pitch;

    public SteamVrTexture(CVRSystem system, uint width, uint height)
    {
        int adapterIndex = -1;
        system.GetDXGIOutputInfo(ref adapterIndex);
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? adapter = null;
        if (adapterIndex >= 0)
            factory.EnumAdapters1((uint)adapterIndex, out adapter).CheckError();
        using (adapter)
        {
            D3D11.D3D11CreateDevice(adapter, adapter == null ? DriverType.Hardware : DriverType.Unknown,
                DeviceCreationFlags.BgraSupport, new[] { FeatureLevel.Level_11_0 },
                out _device, out _context).CheckError();
        }

        try
        {
            _texture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.Shared,
            });
            _pitch = width * 4;
        }
        catch
        {
            _context.Dispose();
            _device.Dispose();
            throw;
        }
    }

    public Texture_t Upload(byte[] bgra)
    {
        _context.UpdateSubresource<byte>(bgra.AsSpan(), _texture, 0, _pitch);
        _context.Flush();
        return new Texture_t { handle = _texture.NativePointer, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Gamma };
    }

    public void Dispose()
    {
        _texture.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
