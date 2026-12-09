using System;
using Cairo;
using NUnit.Framework;

namespace Pinta.Core.Tests;

[TestFixture]
internal sealed class SelectionTransformTest
{
	static SelectionTransformTest ()
	{
		Cairo.Module.Initialize ();
	}

	private const int SurfaceWidth = 20;
	private const int SurfaceHeight = 16;

	// Selection rectangle inside the surface.
	private const int RectX = 2;
	private const int RectY = 3;
	private const int RectWidth = 8;
	private const int RectHeight = 5;

	private static readonly ColorBgra Background = ColorBgra.FromBgra (128, 128, 128, 255);
	private static readonly ColorBgra Transparent = ColorBgra.FromBgra (0, 0, 0, 0);

	// Each pixel inside the rectangle encodes its rectangle-relative
	// coordinates: R = row * RectWidth + col.
	private static ColorBgra PatternPixel (int rel_x, int rel_y)
		=> ColorBgra.FromBgra (0, 0, (byte) (rel_y * RectWidth + rel_x), 255);

	private static ImageSurface CreateSurface ()
	{
		ImageSurface surface = CairoExtensions.CreateImageSurface (Format.Argb32, SurfaceWidth, SurfaceHeight);
		Span<ColorBgra> data = surface.GetPixelData ();

		for (int i = 0; i < data.Length; i++)
			data[i] = Background;

		for (int y = 0; y < RectHeight; y++) {
			for (int x = 0; x < RectWidth; x++)
				data[(RectY + y) * SurfaceWidth + RectX + x] = PatternPixel (x, y);
		}

		surface.MarkDirty ();
		return surface;
	}

	private static DocumentSelection CreateRectangleSelection ()
	{
		DocumentSelection selection = new ();
		selection.CreateRectangleSelection (new RectangleD (RectX, RectY, RectWidth, RectHeight));
		selection.Visible = true;
		return selection;
	}

	private static ColorBgra Pixel (ImageSurface surface, int x, int y)
		=> surface.GetReadOnlyPixelData ()[y * surface.Width + x];

	[TestCase (Document.SelectionTransform.FlipHorizontal)]
	[TestCase (Document.SelectionTransform.FlipVertical)]
	[TestCase (Document.SelectionTransform.Rotate180)]
	[TestCase (Document.SelectionTransform.RotateCW)]
	[TestCase (Document.SelectionTransform.RotateCCW)]
	public void TransformPermutesPixelsExactly (Document.SelectionTransform transform)
	{
		using ImageSurface surface = CreateSurface ();
		DocumentSelection selection = CreateRectangleSelection ();

		Document.SelectionResizeGeometry geometry = Document.CreateSelectionTransformGeometry (selection, transform);
		Document.TransformSelectionPixels (
			surface,
			selection,
			geometry.OldRect,
			geometry.NewRect,
			geometry.NewSelection,
			source => Document.PermuteSelectionPixels (source, transform));

		RectangleI newRect = geometry.NewRect;

		// The transformed selection bounds are the new rectangle.
		Assert.That (geometry.NewSelection.GetBounds (), Is.EqualTo (newRect.ToDouble ()));

		// Every pixel of the new rectangle is the permuted original pixel.
		for (int y = 0; y < newRect.Height; y++) {
			for (int x = 0; x < newRect.Width; x++) {
				// Map the destination pixel back to its source pixel.
				(int sx, int sy) = transform switch {
					Document.SelectionTransform.FlipHorizontal => (RectWidth - 1 - x, y),
					Document.SelectionTransform.FlipVertical => (x, RectHeight - 1 - y),
					Document.SelectionTransform.Rotate180 => (RectWidth - 1 - x, RectHeight - 1 - y),
					Document.SelectionTransform.RotateCW => (y, RectHeight - 1 - x),
					Document.SelectionTransform.RotateCCW => (RectWidth - 1 - y, x),
					_ => throw new ArgumentOutOfRangeException (nameof (transform)),
				};

				Assert.That (
					Pixel (surface, newRect.X + x, newRect.Y + y),
					Is.EqualTo (PatternPixel (sx, sy)),
					$"pixel ({x},{y}) for {transform}");
			}
		}

		// Pixels in the old rectangle but outside the new one are cleared.
		for (int y = RectY; y < RectY + RectHeight; y++) {
			for (int x = RectX; x < RectX + RectWidth; x++) {
				if (newRect.Contains (new PointI (x, y)))
					continue;

				Assert.That (Pixel (surface, x, y), Is.EqualTo (Transparent), $"cleared pixel ({x},{y})");
			}
		}
	}

	[Test]
	public void CornersMoveAsExpected ()
	{
		// Hand-derived corner movements for each transform.
		// Original corners (rectangle-relative): TL (0,0), TR (7,0), BL (0,4), BR (7,4).
		CheckCorner (Document.SelectionTransform.FlipHorizontal, (0, 0), (7, 0));
		CheckCorner (Document.SelectionTransform.FlipHorizontal, (7, 4), (0, 4));
		CheckCorner (Document.SelectionTransform.FlipVertical, (0, 0), (0, 4));
		CheckCorner (Document.SelectionTransform.FlipVertical, (7, 0), (7, 4));
		CheckCorner (Document.SelectionTransform.Rotate180, (0, 0), (7, 4));
		CheckCorner (Document.SelectionTransform.Rotate180, (7, 0), (0, 4));
		CheckCorner (Document.SelectionTransform.RotateCW, (0, 0), (4, 0));
		CheckCorner (Document.SelectionTransform.RotateCW, (7, 0), (4, 7));
		CheckCorner (Document.SelectionTransform.RotateCW, (7, 4), (0, 7));
		CheckCorner (Document.SelectionTransform.RotateCW, (0, 4), (0, 0));
		CheckCorner (Document.SelectionTransform.RotateCCW, (0, 0), (0, 7));
		CheckCorner (Document.SelectionTransform.RotateCCW, (7, 0), (0, 0));
		CheckCorner (Document.SelectionTransform.RotateCCW, (7, 4), (4, 0));
		CheckCorner (Document.SelectionTransform.RotateCCW, (0, 4), (4, 7));

		static void CheckCorner (Document.SelectionTransform transform, (int X, int Y) from, (int X, int Y) to)
		{
			using ImageSurface surface = CreateSurface ();
			DocumentSelection selection = CreateRectangleSelection ();

			var geometry = Document.CreateSelectionTransformGeometry (selection, transform);
			Document.TransformSelectionPixels (
				surface,
				selection,
				geometry.OldRect,
				geometry.NewRect,
				geometry.NewSelection,
				source => Document.PermuteSelectionPixels (source, transform));

			ColorBgra actual = Pixel (surface, geometry.NewRect.X + to.X, geometry.NewRect.Y + to.Y);
			Assert.That (actual, Is.EqualTo (PatternPixel (from.X, from.Y)), $"{transform}: {from} -> {to}");
		}
	}

	[Test]
	public void QuarterTurnIsCenteredWithSwappedDimensions ()
	{
		DocumentSelection selection = CreateRectangleSelection ();

		var geometry = Document.CreateSelectionTransformGeometry (selection, Document.SelectionTransform.RotateCW);

		// Old center is (2 + 8/2, 3 + 5/2) = (6, 5.5); new size is 5x8.
		Assert.That (geometry.NewRect, Is.EqualTo (new RectangleI (4, 2, 5, 8)));
		Assert.That (geometry.NewSelection.GetBounds (), Is.EqualTo (new RectangleD (4, 2, 5, 8)));
	}

	[Test]
	public void FlipKeepsBounds ()
	{
		DocumentSelection selection = CreateRectangleSelection ();

		var geometry = Document.CreateSelectionTransformGeometry (selection, Document.SelectionTransform.FlipHorizontal);

		Assert.That (geometry.NewRect, Is.EqualTo (new RectangleI (RectX, RectY, RectWidth, RectHeight)));
	}

	[Test]
	public void NonRectangularSelectionLeavesOutsidePixelsAlone ()
	{
		using ImageSurface surface = CreateSurface ();
		DocumentSelection selection = new ();
		selection.CreateEllipseSelection (new RectangleD (RectX, RectY, RectWidth, RectHeight));
		selection.Visible = true;

		var geometry = Document.CreateSelectionTransformGeometry (selection, Document.SelectionTransform.FlipHorizontal);
		Document.TransformSelectionPixels (
			surface,
			selection,
			geometry.OldRect,
			geometry.NewRect,
			geometry.NewSelection,
			source => Document.PermuteSelectionPixels (source, Document.SelectionTransform.FlipHorizontal));

		// The flipped center pixel comes from the mirrored source pixel,
		// and pixels outside the selection's bounds are untouched.
		Assert.That (Pixel (surface, RectX + 3, RectY + 2), Is.EqualTo (PatternPixel (4, 2)));
		Assert.That (Pixel (surface, RectX - 1, RectY - 1), Is.EqualTo (Background));
		Assert.That (Pixel (surface, 0, 0), Is.EqualTo (Background));
	}
}
