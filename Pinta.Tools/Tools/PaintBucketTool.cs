//
// PaintBucketTool.cs
//
// Author:
//       Jonathan Pobst <monkey@jpobst.com>
//
// Copyright (c) 2010 Jonathan Pobst
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Cairo;
using Pinta.Core;

namespace Pinta.Tools;

public sealed class PaintBucketTool : FloodTool
{
	private readonly IPaletteService palette;
	private Color fill_color;

	public PaintBucketTool (IServiceProvider services) : base (services)
	{
		palette = services.GetService<IPaletteService> ();
	}

	public override string Name => Translations.GetString ("Paint Bucket");
	public override string Icon => Pinta.Resources.Icons.ToolPaintBucket;
	public override string StatusBarText => Translations.GetString (
		"Left click to fill a region with the primary color, right click to fill with the secondary color." +
		"\nHold Shift to use Global mode."
	);
	public override Gdk.Cursor DefaultCursor => Gdk.Cursor.NewFromTexture (Resources.GetIcon ("Cursor.PaintBucket.png"), 21, 21, null);
	public override Gdk.Key ShortcutKey => new (Gdk.Constants.KEY_F);
	public override int Priority => 29;
	protected override bool CalculatePolygonSet => false;

	protected override void OnMouseDown (Document document, ToolMouseEventArgs e)
	{
		fill_color = e.MouseButton switch {
			MouseButton.Left => palette.PrimaryColor,
			_ => palette.SecondaryColor,
		};

		base.OnMouseDown (document, e);
	}

	protected override void OnFillRegionComputed (Document document, BitMask stencil)
	{
		var surf = document.Layers.ToolLayer.Surface;

		using Context tool_layer_ctx = new (surf) {
			Operator = Operator.Source
		};
		tool_layer_ctx.SetSourceSurface (document.Layers.CurrentUserLayer.Surface, 0, 0);
		tool_layer_ctx.Paint ();

		var hist = new SimpleHistoryItem (Icon, Name);
		hist.TakeSnapshotOfLayer (document.Layers.CurrentUserLayer);

		var color = fill_color.ToColorBgra ();
		var width = surf.Width;
		surf.Flush ();

		// Color in any pixel that the stencil says we need to fill
		long affected_pixels = 0;

		Parallel.For (0, stencil.Height, y => {
			var stencil_width = stencil.Width;
			var dst_data = surf.GetPixelData ();
			long row_count = 0;

			for (var x = 0; x < stencil_width; ++x) {
				if (stencil.Get (x, y)) {
					dst_data[y * width + x] = color;
					row_count++;
				}
			}

			Interlocked.Add (ref affected_pixels, row_count);
		});

		surf.MarkDirty ();

		// Transfer the temp layer to the real one,
		// respecting any selection area
		using Context layer_ctx = document.CreateClippedContext ();
		layer_ctx.Operator = Operator.Source;
		layer_ctx.SetSourceSurface (surf, 0, 0);
		layer_ctx.Paint ();

		document.Layers.ToolLayer.Clear ();
		document.History.PushNewItem (hist);
		document.Workspace.Invalidate ();

		double total_pixels = (double) document.ImageSize.Width * document.ImageSize.Height;
		double percent = Mathematics.RoundToSignificantDigits (affected_pixels * 100.0 / total_pixels, 2);
		string percent_text = percent.ToString ("G2", CultureInfo.InvariantCulture);
		if (percent_text.Contains ('E'))
			percent_text = "<0.01";

		PintaCore.Chrome.SetStatusBarText (Translations.GetString (
			"{0} px² affected ({1}% of the image)",
			affected_pixels.ToString ("N0", CultureInfo.InvariantCulture),
			percent_text));
	}
}
