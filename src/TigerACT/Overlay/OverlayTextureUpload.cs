using TerraFX.Interop.DirectX;
using TigerACT.ActRuntime;

namespace TigerACT.Overlay;

internal static class OverlayTextureUpload
{
    // Only called on the draw thread for a CPU-writable RGBA texture created by Dalamud.
    internal static unsafe bool TryWrite(nint handle, in OffscreenFrameSnapshot frame)
    {
        if (handle == 0 || frame.Width <= 0 || frame.Height <= 0 ||
            (long)frame.Width * frame.Height * 4 != frame.RgbaPixels.Length) return false;

        var view = (ID3D11ShaderResourceView*)handle;
        ID3D11Resource* resource = null;
        ID3D11Device* device = null;
        ID3D11DeviceContext* context = null;
        try
        {
            view->GetResource(&resource);
            if (resource == null) return false;
            D3D11_RESOURCE_DIMENSION type;
            resource->GetType(&type);
            if (type != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D) return false;
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)resource)->GetDesc(&desc);
            if (desc.Width != frame.Width || desc.Height != frame.Height ||
                desc.Format != DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM ||
                desc.Usage != D3D11_USAGE.D3D11_USAGE_DYNAMIC) return false;

            view->GetDevice(&device);
            if (device == null) return false;
            device->GetImmediateContext(&context);
            if (context == null) return false;

            D3D11_MAPPED_SUBRESOURCE mapped;
            if (context->Map(resource, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped) < 0) return false;
            try
            {
                var stride = frame.Width * 4;
                if (mapped.pData == null || mapped.RowPitch < stride) return false;
                for (var y = 0; y < frame.Height; y++)
                {
                    var destination = new Span<byte>((byte*)mapped.pData + y * mapped.RowPitch, stride);
                    frame.RgbaPixels.AsSpan(y * stride, stride).CopyTo(destination);
                }
                return true;
            }
            finally { context->Unmap(resource, 0); }
        }
        finally
        {
            if (context != null) context->Release();
            if (device != null) device->Release();
            if (resource != null) resource->Release();
        }
    }
}
