#nullable enable

using System;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Foundation;

namespace Uno.UI.Tests.CompositionTests;

[UITestClass]
public class Given_HostOverlayDamage
{
	private static readonly Size Window = new(800, 480);

	// The framebuffer host's orientation matrices (rotation, then translation) for an 800x480 panel
	private static Matrix4x4 Orientation(int degrees, float tx, float ty)
	{
		var m = Matrix3x2.CreateRotation((float)(degrees * Math.PI / 180.0)) * Matrix3x2.CreateTranslation(tx, ty);
		return new Matrix4x4(
			m.M11, m.M12, 0, 0,
			m.M21, m.M22, 0, 0,
			0, 0, 1, 0,
			m.M31, m.M32, 0, 1);
	}

	[TestMethod]
	[DataRow(0, 0f, 0f, 10d, 20d, 30d, 40d)]
	[DataRow(90, 800f, 0f, 740d, 10d, 40d, 30d)]
	[DataRow(180, 800f, 480f, 760d, 420d, 30d, 40d)]
	[DataRow(-90, 0f, 480f, 20d, 440d, 40d, 30d)]
	public void When_Orientation_Is_Axis_Aligned_Then_Damage_Maps_Into_Device_Space(int degrees, float tx, float ty, double x, double y, double w, double h)
	{
		var transform = Orientation(degrees, tx, ty);

		Assert.IsTrue(CompositionTarget.IsAxisAligned(transform));

		var mapped = CompositionTarget.ToDevicePixels([new Rect(10, 20, 30, 40)], 1f, transform);

		Assert.AreEqual(1, mapped.Length);
		Assert.AreEqual(x, mapped[0].X, 1e-3);
		Assert.AreEqual(y, mapped[0].Y, 1e-3);
		Assert.AreEqual(w, mapped[0].Width, 1e-3);
		Assert.AreEqual(h, mapped[0].Height, 1e-3);
	}

	[TestMethod]
	public void When_Orientation_Is_Not_Axis_Aligned_Then_It_Is_Rejected()
		=> Assert.IsFalse(CompositionTarget.IsAxisAligned(Orientation(45, 0, 0)));

	[TestMethod]
	public void When_Orientation_Is_Scaled_Then_Damage_Is_Scaled_Before_It_Is_Rotated()
	{
		var mapped = CompositionTarget.ToDevicePixels([new Rect(10, 20, 30, 40)], 2f, Orientation(90, 800f, 0f));

		// Scale first (20,40,60,80), then x' = 800 - y, y' = x
		Assert.AreEqual(680, mapped[0].X, 1e-3);
		Assert.AreEqual(20, mapped[0].Y, 1e-3);
		Assert.AreEqual(80, mapped[0].Width, 1e-3);
		Assert.AreEqual(60, mapped[0].Height, 1e-3);
	}

	[TestMethod]
	public void When_Nothing_Draws_Over_The_Frame_Then_Damage_Is_Unchanged()
	{
		Assert.IsNull(CompositionTarget.WithOverlayDamage(null, null, null, null, Window, 1f));

		var damage = new[] { new Rect(1, 2, 3, 4) };
		Assert.AreSame(damage, CompositionTarget.WithOverlayDamage(damage, [], null, null, Window, 1f));
	}

	[TestMethod]
	public void When_Overlay_Moves_Without_A_New_Frame_Then_Old_And_New_Area_Are_Damaged()
	{
		var oldArea = new Rect(100, 100, 10, 10);
		var newArea = new Rect(300, 200, 10, 10);

		var damage = CompositionTarget.WithOverlayDamage(null, [newArea], [oldArea], null, Window, 1f);

		Assert.IsNotNull(damage);
		Assert.IsTrue(Covers(damage, oldArea));
		Assert.IsTrue(Covers(damage, newArea));
		// Nothing else is repainted
		Assert.IsTrue(damage.Sum(r => r.Width * r.Height) <= 2 * 10 * 10 + 1e-6);
	}

	[TestMethod]
	public void When_Overlay_Disappears_Then_Its_Last_Area_Is_Damaged()
	{
		var lastArea = new Rect(100, 100, 10, 10);

		var damage = CompositionTarget.WithOverlayDamage(null, null, [lastArea], null, Window, 1f);

		Assert.IsNotNull(damage);
		Assert.IsTrue(Covers(damage, lastArea));
	}

	[TestMethod]
	public void When_Frame_And_Overlay_Change_Then_Both_Are_Damaged_And_Clamped_To_The_Window()
	{
		var content = new Rect(0, 0, 50, 50);
		var overlay = new Rect(790, 470, 40, 40);

		var damage = CompositionTarget.WithOverlayDamage([content], [overlay], null, null, Window, 1f);

		Assert.IsNotNull(damage);
		Assert.IsTrue(Covers(damage, content));
		Assert.IsTrue(Covers(damage, new Rect(790, 470, 10, 10)));
		Assert.IsTrue(damage.All(r => r.Right <= Window.Width && r.Bottom <= Window.Height));
	}

	[TestMethod]
	public void When_Counter_Is_Shown_Then_Its_Panel_Is_Damaged()
	{
		var panel = new Rect(0, 0, 120, 80);

		var damage = CompositionTarget.WithOverlayDamage(null, null, null, panel, Window, 1f);

		Assert.IsNotNull(damage);
		Assert.IsTrue(Covers(damage, panel));
	}

	[TestMethod]
	public void When_StockHostSignature_Then_ActionOverloadExists()
	{
		// Stock Uno hosts are compiled against this exact signature
		var m = typeof(CompositionTarget).GetMethod(
			"OnNativePlatformFrameRequested",
			System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
			null,
			[typeof(Uno.UI.Composition.Drawing.ISwapChain), typeof(Matrix4x4?), typeof(Action<Uno.UI.Composition.Drawing.IDrawingSession>)],
			null);
		Assert.IsNotNull(m);
	}

	private static bool Covers(Rect[] regions, Rect area)
		=> regions.Any(r => r.Left <= area.Left + 1e-6 && r.Top <= area.Top + 1e-6 && r.Right >= area.Right - 1e-6 && r.Bottom >= area.Bottom - 1e-6);
}
