#nullable enable

using System.Collections.Generic;
using Uno.UI.Composition.Drawing;
using Windows.Foundation;

namespace Microsoft.UI.Xaml.Media;

/// <summary>
/// Pixels a host draws on top of the composed frame (e.g. a software cursor). The frame is repainted under the
/// overlay's area, so only that area needs to be damaged, and a frame whose overlay did not change need not be drawn again.
/// </summary>
internal interface IHostOverlay
{
	/// <summary>Where <see cref="Draw"/> paints, in window (logical) coordinates, including antialiasing margins. May be empty.</summary>
	IReadOnlyList<Rect> Bounds { get; }

	/// <summary>Differs from the last drawn overlay's value whenever its pixels or <see cref="Bounds"/> would.</summary>
	long Version { get; }

	/// <summary>Draws under the same orientation and DPI transform as the content.</summary>
	void Draw(IDrawingSession session);
}
