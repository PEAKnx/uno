#nullable enable

using System;
using Windows.Foundation;

namespace Uno.UI.Composition.Drawing;

/// <summary>
/// Layer cache (opt-in): a collapsed visual subtree (picture collapsing, see Visual) is drawn as a raster image of its
/// recording that the backend keeps, so an unchanged subtree costs one image draw per frame instead of replaying all
/// its draw calls. Pays off on GPUs with a high cost per draw call. The image covers the layout bounds of the subtree
/// plus <see cref="BoundsMargin"/>; content painted further outside is cut off. Subtrees larger than
/// <see cref="MaxTextureSize"/> or <see cref="MaxPixels"/> are not collapsed, so their children are cached one by one.
/// </summary>
public static class RenderLayerCache
{
	/// <summary>Turns the layer cache on (default: off, or the environment variable UNO_SKIA_LAYER_CACHE=1).</summary>
	public static bool IsEnabled { get; set; } = Environment.GetEnvironmentVariable("UNO_SKIA_LAYER_CACHE") == "1";

	/// <summary>Maximum width and height of a layer image, in device pixels.</summary>
	public static int MaxTextureSize { get; set; } = 2048;

	/// <summary>Maximum area of a layer image, in device pixels.</summary>
	public static long MaxPixels { get; set; } = 2_000_000;

	/// <summary>
	/// While the layer cache is on: frames a subtree has to stay unchanged before it is collapsed (default: the
	/// picture collapsing default, or UNO_SKIA_COLLAPSE_FRAMES). Small values collapse widgets soon after they appear.
	/// </summary>
	public static int? CollapseFrameThreshold { get; set; } = ReadInt("UNO_SKIA_COLLAPSE_FRAMES");

	/// <summary>While the layer cache is on: minimum visual count of a collapsed subtree (UNO_SKIA_COLLAPSE_VISUALS).</summary>
	public static int? CollapseVisualCountThreshold { get; set; } = ReadInt("UNO_SKIA_COLLAPSE_VISUALS");

	private static int? ReadInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : null;

	/// <summary>Margin around the subtree's layout bounds covered by a layer image (antialiasing, strokes), in units.</summary>
	public static float BoundsMargin { get; set; } = 2;

	// Diagnostics: subtrees drawn as image / replayed although cacheable, images created
	public static long ImagesDrawn;
	public static long Replays;
	public static long ImagesCreated;
}

/// <summary>A render record that can be drawn as a cached raster image (see <see cref="RenderLayerCache"/>).</summary>
public interface ILayerCacheRecord
{
	/// <summary>
	/// Draws the record as its cached image when the session's transform allows it (axis-aligned: scale and rotation by
	/// a multiple of 90 degrees). <paramref name="bounds"/> is the area to cover in the record's own units,
	/// <paramref name="deviceScale"/> the scale the frame is presented with (device pixels per unit). False when nothing
	/// was drawn (transform or size not supported): the caller replays the record instead.
	/// </summary>
	bool TryReplayCached(IDrawingSession into, Rect bounds, float deviceScale);
}
