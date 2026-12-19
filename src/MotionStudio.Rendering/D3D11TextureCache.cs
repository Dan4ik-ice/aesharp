using MotionStudio.Core;
using MotionStudio.Domain;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MotionStudio.Rendering;

/// <summary>
/// Manages reusable Direct3D 11 GPU textures (ID3D11Texture2D + ID3D11ShaderResourceView)
/// with dynamic Map(WriteDiscard) streaming for video frames, reference-equality skip for
/// static images/paused frames, text-signature caching for text layers, and bounded LRU eviction.
/// </summary>
internal sealed unsafe class D3D11TextureCache : IDisposable
{
    private const int MaxCachedTextures = 256;

    private readonly record struct TextSignature(int Width, int Height, string Text, RenderColorRgba Color, TextStyle Style);

    private sealed class CachedTextureEntry : IDisposable
    {
        public Guid KeyId { get; }
        public ID3D11Texture2D Texture { get; }
        public ID3D11ShaderResourceView ShaderResourceView { get; }
        public int Width { get; }
        public int Height { get; }
        public DecodedFrameData? LastUploadedFrame { get; set; }
        public TextSignature? LastTextSignature { get; set; }

        public CachedTextureEntry(Guid keyId, ID3D11Texture2D texture, ID3D11ShaderResourceView srv, int width, int height)
        {
            KeyId = keyId;
            Texture = texture;
            ShaderResourceView = srv;
            Width = width;
            Height = height;
        }

        public void Dispose()
        {
            ShaderResourceView.Dispose();
            Texture.Dispose();
        }
    }

    private readonly Dictionary<Guid, LinkedListNode<CachedTextureEntry>> _map = [];
    private readonly LinkedList<CachedTextureEntry> _lru = [];

    public int Count => _map.Count;

    /// <summary>
    /// Gets or updates a dynamic GPU texture for a decoded BGRA8888 image or video frame.
    /// Avoids texture reallocation whenever dimensions match, and skips upload when the
    /// exact same DecodedFrameData reference is already resident on the GPU.
    /// </summary>
    public ID3D11ShaderResourceView? GetOrUploadPixelFrame(
        ID3D11Device device,
        ID3D11DeviceContext context,
        Guid keyId,
        DecodedFrameData frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < frame.Width * frame.Height * 4)
        {
            return null;
        }

        if (_map.TryGetValue(keyId, out var node))
        {
            Touch(node);
            var existing = node.Value;

            if (existing.Width == frame.Width && existing.Height == frame.Height)
            {
                if (ReferenceEquals(existing.LastUploadedFrame, frame))
                {
                    return existing.ShaderResourceView;
                }

                UploadBytes(context, existing.Texture, frame.BgraPixels, frame.Width, frame.Height);
                existing.LastUploadedFrame = frame;
                existing.LastTextSignature = null;
                return existing.ShaderResourceView;
            }

            // Dimensions changed: replace GPU texture cleanly
            RemoveNode(node);
        }

        var created = CreateDynamicTextureEntry(device, keyId, frame.Width, frame.Height);
        if (created is null)
        {
            return null;
        }

        UploadBytes(context, created.Texture, frame.BgraPixels, frame.Width, frame.Height);
        created.LastUploadedFrame = frame;
        Insert(created);
        return created.ShaderResourceView;
    }

    /// <summary>
    /// Gets or rasterizes + uploads a cached GPU texture for a Text layer.
    /// Re-rasterizes and uploads ONLY when text content or target dimensions change.
    /// </summary>
    public ID3D11ShaderResourceView? GetOrUpdateTextTexture(
        ID3D11Device device,
        ID3D11DeviceContext context,
        Guid layerId,
        string text,
        int width,
        int height,
        RenderColorRgba accentColor,
        TextStyle? textStyle = null)
    {
        var texW = Math.Clamp(width, 64, D3D11TextRasterizer.MaxTextureWidth);
        var texH = Math.Clamp(height, 32, D3D11TextRasterizer.MaxTextureHeight);
        var effectiveStyle = textStyle ?? TextStyle.Default;
        var signature = new TextSignature(texW, texH, text, accentColor, effectiveStyle);

        if (_map.TryGetValue(layerId, out var node))
        {
            Touch(node);
            if (node.Value.LastTextSignature == signature)
            {
                return node.Value.ShaderResourceView;
            }
        }

        var rasterized = D3D11TextRasterizer.Rasterize(text, texW, texH, accentColor, effectiveStyle);
        if (rasterized is null)
        {
            return null;
        }

        var srv = GetOrUploadPixelFrame(device, context, layerId, rasterized);
        if (srv is not null && _map.TryGetValue(layerId, out var updatedNode))
        {
            updatedNode.Value.LastTextSignature = signature;
        }

        return srv;
    }

    public void Evict(Guid keyId)
    {
        if (_map.TryGetValue(keyId, out var node))
        {
            RemoveNode(node);
        }
    }

    public void Clear()
    {
        foreach (var entry in _lru)
        {
            entry.Dispose();
        }
        _lru.Clear();
        _map.Clear();
    }

    private static CachedTextureEntry? CreateDynamicTextureEntry(ID3D11Device device, Guid keyId, int width, int height)
    {
        ID3D11Texture2D? texture = null;
        try
        {
            var desc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.None
            };

            texture = device.CreateTexture2D(desc);
            var srv = device.CreateShaderResourceView(texture);
            return new CachedTextureEntry(keyId, texture, srv, width, height);
        }
        catch
        {
            texture?.Dispose();
            return null;
        }
    }

    private static void UploadBytes(ID3D11DeviceContext context, ID3D11Texture2D texture, byte[] bgraPixels, int width, int height)
    {
        var mapped = context.Map(texture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var srcRowBytes = width * 4;
            var dstRowPitch = (int)mapped.RowPitch;

            fixed (byte* srcBase = bgraPixels)
            {
                byte* dstBase = (byte*)mapped.DataPointer;
                if (dstRowPitch == srcRowBytes)
                {
                    Buffer.MemoryCopy(srcBase, dstBase, (long)dstRowPitch * height, (long)srcRowBytes * height);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + ((long)y * srcRowBytes),
                            dstBase + ((long)y * dstRowPitch),
                            dstRowPitch,
                            srcRowBytes);
                    }
                }
            }
        }
        finally
        {
            context.Unmap(texture, 0);
        }
    }

    private void Insert(CachedTextureEntry entry)
    {
        var node = new LinkedListNode<CachedTextureEntry>(entry);
        _lru.AddFirst(node);
        _map[entry.KeyId] = node;

        while (_map.Count > MaxCachedTextures && _lru.Last is not null)
        {
            RemoveNode(_lru.Last);
        }
    }

    private void Touch(LinkedListNode<CachedTextureEntry> node)
    {
        if (!ReferenceEquals(_lru.First, node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private void RemoveNode(LinkedListNode<CachedTextureEntry> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.KeyId);
        node.Value.Dispose();
    }

    public void Dispose()
    {
        Clear();
    }
}
