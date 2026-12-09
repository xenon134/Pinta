//
// SelectionResizeHandles.cs
//
// Edge and corner handles that resize the selection and the pixels inside it.
// Dragging converts the pointer motion into whole image pixels, so the new
// selection size always snaps to an integer pixel grid.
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
using Pinta.Core;

namespace Pinta.Gui.Widgets;

/// <summary>
/// Tracks a selection resize drag and draws the handles and rubber band.
/// All sizes are snapped to whole image pixels.
/// </summary>
internal sealed class SelectionResizeHandles
{
	private const double HANDLE_SIZE = 9.0;
	private const double HIT_SIZE = HANDLE_SIZE + 4.0;

	private ResizeHandle active;
	private PointD start_point;
	private RectangleD start_bounds;

	public bool IsDragging => active != ResizeHandle.None;

	/// <summary>
	/// The selection bounds the current drag would produce.
	/// </summary>
	public RectangleD PreviewBounds { get; private set; }

	public void Begin (ResizeHandle handle, PointD view_point, RectangleD selection_bounds)
	{
		active = handle;
		start_point = view_point;
		start_bounds = selection_bounds;
		PreviewBounds = selection_bounds;
	}

	public void Cancel ()
	{
		active = ResizeHandle.None;
	}

	/// <summary>
	/// Recompute the preview bounds for a new pointer position.
	/// Returns true if the preview actually changed.
	/// </summary>
	public bool Update (PointD view_point, double scale)
	{
		if (!IsDragging || scale <= 0)
			return false;

		// Snap the pointer motion to whole image pixels.
		int dx = (int) Math.Round ((view_point.X - start_point.X) / scale);
		int dy = (int) Math.Round ((view_point.Y - start_point.Y) / scale);

		double left = start_bounds.X;
		double top = start_bounds.Y;
		double right = start_bounds.X + start_bounds.Width;
		double bottom = start_bounds.Y + start_bounds.Height;

		switch (active) {
			case ResizeHandle.W:
			case ResizeHandle.NW:
			case ResizeHandle.SW:
				left += dx;
				break;
			case ResizeHandle.E:
			case ResizeHandle.NE:
			case ResizeHandle.SE:
				right += dx;
				break;
		}

		switch (active) {
			case ResizeHandle.N:
			case ResizeHandle.NW:
			case ResizeHandle.NE:
				top += dy;
				break;
			case ResizeHandle.S:
			case ResizeHandle.SW:
			case ResizeHandle.SE:
				bottom += dy;
				break;
		}

		// Keep at least one pixel in each dimension, and never let the dragged
		// edge cross the opposite one.
		if (right - left < 1) {
			if (left != start_bounds.X)
				left = right - 1;
			else
				right = left + 1;
		}

		if (bottom - top < 1) {
			if (top != start_bounds.Y)
				top = bottom - 1;
			else
				bottom = top + 1;
		}

		RectangleD new_bounds = new (left, top, right - left, bottom - top);

		if (new_bounds == PreviewBounds)
			return false;

		PreviewBounds = new_bounds;
		return true;
	}

	/// <summary>
	/// Test whether a view point lands on one of the handle squares.
	/// </summary>
	public static ResizeHandle HitTest (RectangleD selection_bounds, double scale, PointD view_point)
	{
		if (selection_bounds.Width < 1 || selection_bounds.Height < 1)
			return ResizeHandle.None;

		double left = selection_bounds.X * scale;
		double top = selection_bounds.Y * scale;
		double right = (selection_bounds.X + selection_bounds.Width) * scale;
		double bottom = (selection_bounds.Y + selection_bounds.Height) * scale;

		double tolerance = HIT_SIZE / 2.0;

		ResizeHandle result = ResizeHandle.None;
		double best_distance = double.MaxValue;

		foreach (ResizeHandle handle in Enum.GetValues<ResizeHandle> ()) {
			if (handle == ResizeHandle.None)
				continue;

			PointD center = GetHandleCenter (left, top, right, bottom, handle);

			double dx = view_point.X - center.X;
			double dy = view_point.Y - center.Y;

			if (Math.Abs (dx) > tolerance || Math.Abs (dy) > tolerance)
				continue;

			double distance = dx * dx + dy * dy;
			if (distance < best_distance) {
				best_distance = distance;
				result = handle;
			}
		}

		return result;
	}

	private static PointD GetHandleCenter (
		double left,
		double top,
		double right,
		double bottom,
		ResizeHandle handle)
	{
		double x = handle switch {
			ResizeHandle.NW or ResizeHandle.W or ResizeHandle.SW => left,
			ResizeHandle.NE or ResizeHandle.E or ResizeHandle.SE => right,
			_ => (left + right) / 2.0,
		};

		double y = handle switch {
			ResizeHandle.NW or ResizeHandle.N or ResizeHandle.NE => top,
			ResizeHandle.SW or ResizeHandle.S or ResizeHandle.SE => bottom,
			_ => (top + bottom) / 2.0,
		};

		return new PointD (x, y);
	}

	public void Draw (Gtk.Snapshot snapshot, RectangleD selection_bounds, double scale)
	{
		RectangleD bounds = IsDragging ? PreviewBounds : selection_bounds;

		if (bounds.Width < 1 || bounds.Height < 1)
			return;

		double left = bounds.X * scale;
		double top = bounds.Y * scale;
		double right = (bounds.X + bounds.Width) * scale;
		double bottom = (bounds.Y + bounds.Height) * scale;

		if (IsDragging)
			DrawRubberBand (snapshot, left, top, right, bottom);

		Gdk.RGBA fill = new () { Red = 1, Green = 1, Blue = 1, Alpha = 1 };
		Gdk.RGBA border = new () { Red = 0.25f, Green = 0.25f, Blue = 0.25f, Alpha = 1 };

		foreach (ResizeHandle handle in Enum.GetValues<ResizeHandle> ()) {
			if (handle == ResizeHandle.None)
				continue;

			PointD center = GetHandleCenter (left, top, right, bottom, handle);
			Graphene.Rect rect = Graphene.Rect.Alloc ();
			rect.Init (
				(float) (center.X - HANDLE_SIZE / 2.0),
				(float) (center.Y - HANDLE_SIZE / 2.0),
				(float) HANDLE_SIZE,
				(float) HANDLE_SIZE);

			Gsk.PathBuilder builder = Gsk.PathBuilder.New ();
			builder.AddRect (rect);
			Gsk.Path path = builder.ToPath ();

			snapshot.AppendFill (path, Gsk.FillRule.Winding, fill);
			snapshot.AppendStroke (path, Gsk.Stroke.New (1.0f), border);
		}
	}

	private static void DrawRubberBand (
		Gtk.Snapshot snapshot,
		double left,
		double top,
		double right,
		double bottom)
	{
		Graphene.Rect rect = Graphene.Rect.Alloc ();
		rect.Init ((float) left, (float) top, (float) (right - left), (float) (bottom - top));

		Gsk.PathBuilder builder = Gsk.PathBuilder.New ();
		builder.AddRect (rect);
		Gsk.Path path = builder.ToPath ();

		Gsk.Stroke stroke = Gsk.Stroke.New (1.0f);
		stroke.SetDash ([4.0f, 4.0f]);
		Gdk.RGBA accent = new () { Red = 0.0f, Green = 0.4f, Blue = 0.75f, Alpha = 1 };
		snapshot.AppendStroke (path, stroke, accent);
	}
}
