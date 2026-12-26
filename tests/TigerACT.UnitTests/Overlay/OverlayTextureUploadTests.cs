using TerraFX.Interop.DirectX;
using TigerACT.ActRuntime;
using TigerACT.Overlay;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public sealed class OverlayTextureUploadTests
{
    [Fact]
    public unsafe void SoftwareDeviceReusesTextureAndPreservesEveryPixel()
    {
        const int width = 13, height = 7, stride = width * 4;
        ID3D11Device* device = null;
        ID3D11DeviceContext* context = null;
        ID3D11Texture2D* image = null;
        ID3D11Texture2D* readback = null;
        ID3D11ShaderResourceView* view = null;
        try
        {
            Assert.True(DirectX.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, default, 0, null,
                0, D3D11.D3D11_SDK_VERSION, &device, null, &context) >= 0);
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, SampleDesc = new() { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            Assert.True(device->CreateTexture2D(&desc, null, &image) >= 0);
            Assert.True(device->CreateShaderResourceView((ID3D11Resource*)image, null, &view) >= 0);
            desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            Assert.True(device->CreateTexture2D(&desc, null, &readback) >= 0);

            var pixels = new byte[stride * height];
            Assert.False(OverlayTextureUpload.TryWrite((nint)view, new(pixels, height, width, 0)));
            var random = new Random(91);
            for (var n = 0; n < 8; n++)
            {
                random.NextBytes(pixels);
                Assert.True(OverlayTextureUpload.TryWrite((nint)view, new(pixels, width, height, n)));
                context->CopyResource((ID3D11Resource*)readback, (ID3D11Resource*)image);
                D3D11_MAPPED_SUBRESOURCE result;
                Assert.True(context->Map((ID3D11Resource*)readback, 0, D3D11_MAP.D3D11_MAP_READ, 0, &result) >= 0);
                try
                {
                    for (var y = 0; y < height; y++)
                    {
                        var row = new ReadOnlySpan<byte>((byte*)result.pData + y * result.RowPitch, stride);
                        Assert.True(row.SequenceEqual(pixels.AsSpan(y * stride, stride)));
                    }
                }
                finally { context->Unmap((ID3D11Resource*)readback, 0); }
            }
        }
        finally
        {
            if (view != null) view->Release();
            if (readback != null) readback->Release();
            if (image != null) image->Release();
            if (context != null) context->Release();
            if (device != null) device->Release();
        }
    }
}
