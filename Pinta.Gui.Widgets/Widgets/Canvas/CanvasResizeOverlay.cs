// 
// CanvasResizeOverlay.cs
//  
// Floating size label shown while dragging a canvas resize handle.
// It is drawn in an overlay above the canvas viewport so that it can follow
// the pointer even when the pointer leaves the image.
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
using Cairo;
using Pinta.Core;

namespace Pinta.Gui.Widgets;

/// <summary>
/// Draws the canvas resize size label near the pointer. The label lives in an
/// overlay that covers the whole canvas viewport, so it stays next to the
/// cursor even when a resize drag moves the pointer outside the image.
/// </summary>
[GObject.Subclass<Gtk.DrawingArea>]
internal sealed partial class CanvasResizeOverlay
{
	private const double LABEL_OFFSET = 14.0;
	private const double LABEL_PADDING_X = 5.0;
	private const double LABEL_PADDING_Y = 3.0;
	private const double LABEL_MARGIN = 2.0;

	private Size? preview_size;
	private PointD pointer;

	public static new CanvasResizeOverlay New ()
		=> NewWithProperties ([]);

	partial void Initialize ()
	{
		Hexpand = true;
		Vexpand = true;
		CanTarget = false;
		CanFocus = false;

		SetDrawFunc ((area, context, width, height) => Draw (context, new Size (width, height)));
	}

	/// <summary>
	/// Show the label with the given canvas size at the pointer position.
	/// The position is relative to this widget's allocation.
	/// </summary>
	public void ShowLabel (Size size, PointD position)
	{
		preview_size = size;
		pointer = position;
		QueueDraw ();
	}

	public void HideLabel ()
	{
		if (preview_size is null)
			return;

		preview_size = null;
		QueueDraw ();
	}

	private void Draw (Context cr, Size size)
	{
		if (preview_size is not Size preview)
			return;

		using Pango.Layout layout = CreatePangoLayout ($"{preview.Width} × {preview.Height}");
		layout.GetPixelSize (out int textWidth, out int textHeight);

		// Place the label down and to the right of the pointer, flipping it
		// when there is not enough room, then keep it inside the viewport.
		double label_width = textWidth + 2 * LABEL_PADDING_X;
		double label_height = textHeight + 2 * LABEL_PADDING_Y;

		double label_x = pointer.X + LABEL_OFFSET;
		double label_y = pointer.Y + LABEL_OFFSET;

		if (label_x + label_width + LABEL_MARGIN > size.Width)
			label_x = pointer.X - label_width - LABEL_OFFSET;

		if (label_y + label_height + LABEL_MARGIN > size.Height)
			label_y = pointer.Y - label_height - LABEL_OFFSET;

		label_x = Math.Clamp (label_x, LABEL_MARGIN, Math.Max (LABEL_MARGIN, size.Width - label_width - LABEL_MARGIN));
		label_y = Math.Clamp (label_y, LABEL_MARGIN, Math.Max (LABEL_MARGIN, size.Height - label_height - LABEL_MARGIN));

		cr.SetSourceRgba (0, 0, 0, 0.75);
		cr.Rectangle (label_x, label_y, label_width, label_height);
		cr.Fill ();

		cr.SetSourceRgba (1, 1, 1, 1);
		cr.MoveTo (label_x + LABEL_PADDING_X, label_y + LABEL_PADDING_Y);
		PangoCairo.Functions.ShowLayout (cr, layout);
	}
}
