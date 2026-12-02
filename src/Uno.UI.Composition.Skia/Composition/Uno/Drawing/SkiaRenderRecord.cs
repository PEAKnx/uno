#nullable enable

using System;
using System.Collections.Concurrent;
using SkiaSharp;
using Windows.Foundation;

namespace Uno.UI.Composition.Drawing;

/// <summary>SkiaSharp-backed <see cref="IRenderRecord"/> holding a native <c>SKPicture</c> handle.</summary>
internal sealed class SkiaRenderRecord : IRenderRecord, ILayerCacheRecord
{
	private static readonly SKSamplingOptions s_layerSampling = new(SKFilterMode.Nearest);
	// Layers waiting for their texture: a lazy picture image is rendered again on every draw by a GPU canvas
	private static readonly ConcurrentQueue<SkiaRenderRecord> s_pendingUploads = new();

	// Layer cache: the picture rasterized in device pixels under _layerLinear (the transform without translation);
	// _layerOffset is where the bounds started inside the image's first pixel
	private SKImage? _layer;
	private SKMatrix _layerLinear;
	private SKPoint _layerOffset;
	private Rect _layerBounds;

	public SkiaRenderRecord(IntPtr picture) => _picture = picture;

	/// <summary>
	/// Keeps the managed picture alive so it can be handed out as frame data. SkiaSharp has no public way to wrap
	/// an existing handle, so the managed object has to be the one EndRecording produced.
	/// </summary>
	public SkiaRenderRecord(SKPicture picture)
	{
		_managed = picture;
		_picture = picture.Handle;
	}

	// The owned native SKPicture handle; IntPtr.Zero once disposed, or if nothing was recorded.
	private IntPtr _picture;
	private SKPicture? _managed;

	public object? FrameData => _managed;

	// Backend-bound: an SKPicture only replays onto an SKCanvas, so `into` must be a Skia session (guaranteed by
	// the single-registered-backend invariant). The cast is the backend recognizing its own session type.
	public void Replay(IDrawingSession into)
	{
		if (_picture != IntPtr.Zero && into is SkiaDrawingSession session)
		{
			unsafe
			{
				UnoSkiaApi.sk_canvas_draw_picture(session.Canvas.Handle, _picture, null, IntPtr.Zero);
			}
		}
	}

	public bool TryReplayCached(IDrawingSession into, Rect bounds, float deviceScale)
	{
		if (_managed is not { } picture || into is not SkiaDrawingSession session || deviceScale <= 0)
		{
			return false;
		}
		var canvas = session.Canvas;
		// Rasterized in device pixels: the frame is recorded in units and presented with deviceScale
		var m = canvas.TotalMatrix.PostConcat(SKMatrix.CreateScale(deviceScale, deviceScale));
		// Axis-aligned only: the image is drawn untransformed in device pixels
		if (m.Persp0 != 0 || m.Persp1 != 0 || m.Persp2 != 1
			|| !((m.SkewX == 0 && m.SkewY == 0) || (m.ScaleX == 0 && m.ScaleY == 0)))
		{
			return false;
		}
		var device = m.MapRect(new SKRect((float)bounds.Left, (float)bounds.Top, (float)bounds.Right, (float)bounds.Bottom));
		var linear = m;
		linear.TransX = 0;
		linear.TransY = 0;
		lock (this)
		{
		if (_layer is null || linear != _layerLinear || bounds != _layerBounds)
		{
			_layer?.Dispose();
			_layer = null;
			var left = MathF.Floor(device.Left);
			var top = MathF.Floor(device.Top);
			var width = (int)MathF.Ceiling(device.Right - left);
			var height = (int)MathF.Ceiling(device.Bottom - top);
			if (width <= 0 || height <= 0 || width > RenderLayerCache.MaxTextureSize || height > RenderLayerCache.MaxTextureSize
				|| (long)width * height > RenderLayerCache.MaxPixels)
			{
				return false;
			}
			// Device pixels of the current placement: drawn where it was created, the image matches direct drawing
			// pixel for pixel; a moved one lands on whole pixels (up to half a pixel off)
			var toImage = m.PostConcat(SKMatrix.CreateTranslation(-left, -top));
			// Lazy picture image: a GPU canvas rasterizes it once into a texture and keeps it
			_layer = SKImage.FromPicture(picture, new SKSizeI(width, height), toImage);
			if (_layer is null)
			{
				return false;
			}
			_layerLinear = linear;
			_layerBounds = bounds;
			_layerOffset = new SKPoint(device.Left - left, device.Top - top);
			RenderLayerCache.ImagesCreated++;
			s_pendingUploads.Enqueue(this);
		}

		canvas.Save();
		canvas.ResetMatrix();
		canvas.Scale(1 / deviceScale);
		canvas.DrawImage(_layer, MathF.Round(device.Left - _layerOffset.X), MathF.Round(device.Top - _layerOffset.Y), s_layerSampling, null);
		canvas.Restore();
		return true;
		}
	}

	/// <summary>Render thread with <paramref name="context"/> current: turns new layer images into textures (drawn once).</summary>
	internal static void UploadPendingLayers(GRContext context)
	{
		while (s_pendingUploads.TryDequeue(out var record))
		{
			lock (record)
			{
				if (record._layer is not { IsTextureBacked: false } lazy)
				{
					continue;
				}
				if (lazy.ToTextureImage(context) is { } texture)
				{
					record._layer = texture;
					// A frame recorded before keeps its own reference to the lazy image
					lazy.Dispose();
				}
			}
		}
	}

	public void Dispose()
	{
		lock (this)
		{
			_layer?.Dispose();
			_layer = null;
		}
		if (_managed is { } managed)
		{
			// The managed wrapper owns the same handle, so releasing it twice would over-unref.
			_managed = null;
			_picture = IntPtr.Zero;
			managed.Dispose();
			return;
		}

		if (_picture != IntPtr.Zero)
		{
			UnoSkiaApi.sk_refcnt_safe_unref(_picture);
			_picture = IntPtr.Zero;
		}
	}
}
