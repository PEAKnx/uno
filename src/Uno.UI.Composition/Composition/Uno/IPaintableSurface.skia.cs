#nullable enable

using System.Numerics;
using Uno.UI.Composition.Drawing;

namespace Uno.UI.Composition
{
	/// <summary>
	/// A composition surface whose content is produced by a per-frame <see cref="Paint"/> callback into the neutral
	/// <see cref="IDrawingSession"/> (as opposed to <see cref="CompositionImageSurface"/>, which is backed by a fixed
	/// texture). A <see cref="CompositionSurfaceBrush"/> over one repaints it every frame, so the content stays live
	/// and resolution-independent. Backend-neutral — nothing SkiaSharp crosses this seam.
	/// </summary>
	internal interface IPaintableSurface
	{
		/// <param name="bounds">The target rectangle the brush is painting into; a resolution-independent surface
		/// (e.g. SVG) renders to fill it, so it stays crisp at any size. Fixed-size sources may ignore it.</param>
		internal void Paint(IDrawingSession session, float opacity, global::Windows.Foundation.Rect bounds);
		internal Vector2 Size { get; }

		/// <summary>
		/// The surface can paint something else in every frame (e.g. another visual's content), so a visual painting
		/// it is not cached. A static surface (a parsed SVG) returns false and is cached like any other content.
		/// </summary>
		internal bool RepaintsEveryFrame => true;
	}
}
