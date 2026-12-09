//
// MoveSelectedTool.cs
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
using Cairo;
using Pinta.Core;

namespace Pinta.Tools;

public sealed class MoveSelectedTool : BaseTransformTool
{
	// Screen-pixel distances that decide what a mouse press does. A drag
	// may only start within 50 px of the selection (or inside it); a left
	// click farther than 100 px away deselects (like Ctrl+D). Presses in
	// between, and clicks that do not become drags, do nothing.
	private const double DragStartDistance = 50.0;
	private const double DeselectDistance = 100.0;

	// Pointer movement (screen pixels) beyond which a press counts as a
	// drag rather than a click.
	private const double ClickMovement = 5.0;

	private MovePixelsHistoryItem? hist;
	private DocumentSelection? original_selection;
	private readonly Matrix original_transform = CairoExtensions.CreateIdentityMatrix ();

	private ToolMouseEventArgs? mouse_press;
	private double mouse_press_distance;
	private bool mouse_press_may_drag;
	private bool transform_started;

	private readonly SystemManager system_manager;
	public MoveSelectedTool (IServiceProvider services) : base (services)
	{
		system_manager = services.GetService<SystemManager> ();
	}

	public override string Name => Translations.GetString ("Move Selected Pixels");
	public override string Icon => Pinta.Resources.Icons.ToolMove;
	// Translators: {0} is 'Ctrl', or a platform-specific key such as 'Command' on macOS.
	public override string StatusBarText => Translations.GetString (
		"Left click and drag the selection to move selected content." +
		"\nClick far from the selection to deselect." +
		"\nHold {0} to scale instead of move." +
		"\nRight click and drag the selection to rotate selected content." +
		"\nHold Shift to rotate in steps." +
		"\nUse arrow keys to move selected content by a single pixel.",
		system_manager.CtrlLabel ());

	public override Gdk.Cursor DefaultCursor => Gdk.Cursor.NewFromTexture (Resources.GetIcon (Pinta.Resources.Icons.ToolMoveCursor), 0, 0, null);
	public override Gdk.Key ShortcutKey => new (Gdk.Constants.KEY_M);
	public override int Priority => 5;

	protected override RectangleD GetSourceRectangle (Document document)
		=> document.Selection.GetBounds ();

	/// <summary>
	/// Nothing can be moved unless part of the image is selected.
	/// Note that deselecting does not clear the selection polygons: it replaces
	/// them with a full-canvas selection that is marked as not visible.
	/// </summary>
	protected override bool CanStartTransform (Document document)
		=> document.Selection.Visible && document.Selection.SelectionPolygons.Count > 0;

	protected override void OnMouseDown (Document document, ToolMouseEventArgs e)
	{
		// Do not start the transform yet: that would immediately lift the
		// pixels into the SelectionLayer, and a plain click must not move
		// (or lift) anything. The transform starts in OnMouseMove once the
		// press turns into a drag.
		mouse_press = e;
		mouse_press_distance = GetDistanceToSelection (document, e.PointDouble);
		mouse_press_may_drag = mouse_press_distance <= DragStartDistance
			&& document.Workspace.PointInCanvas (e.PointDouble);
		transform_started = false;
	}

	protected override void OnMouseMove (Document document, ToolMouseEventArgs e)
	{
		if (!transform_started) {
			if (mouse_press is null || !mouse_press_may_drag)
				return;

			if (e.WindowPoint.DistanceSquared (mouse_press.WindowPoint) <= ClickMovement * ClickMovement)
				return;

			transform_started = true;
			base.OnMouseDown (document, mouse_press);
		}

		base.OnMouseMove (document, e);
	}

	protected override void OnMouseUp (Document document, ToolMouseEventArgs e)
	{
		if (transform_started) {
			transform_started = false;
			mouse_press = null;
			base.OnMouseUp (document, e);
			return;
		}

		ToolMouseEventArgs? press = mouse_press;
		mouse_press = null;

		if (press is null)
			return;

		// The press never became a drag, so it was a click -- unless the
		// pointer was dragged far while outside drag-start range, in
		// which case it does nothing at all. A left click far from the
		// selection deselects (same as Ctrl+D); clicks near or inside
		// the selection do nothing.
		bool was_click = e.WindowPoint.DistanceSquared (press.WindowPoint) <= ClickMovement * ClickMovement;

		if (was_click
			&& press.MouseButton == MouseButton.Left
			&& mouse_press_distance > DeselectDistance
			&& document.Selection.Visible)
			PintaCore.Actions.Edit.Deselect.Activate ();
	}

	/// <summary>
	/// Distance from a canvas point to the selection, in screen pixels:
	/// zero if the point is inside the selection, otherwise the distance
	/// to the nearest selection edge.
	/// </summary>
	private static double GetDistanceToSelection (Document document, PointD point)
	{
		DocumentSelection selection = document.Selection;

		if (!selection.Visible || selection.SelectionPolygons.Count == 0)
			return double.PositiveInfinity;

		using Context g = CairoExtensions.CreatePathContext ();
		g.AppendPath (selection.SelectionPath);
		g.FillRule = FillRule.EvenOdd;

		if (g.InFill (point.X, point.Y))
			return 0;

		double min_distance_squared = double.PositiveInfinity;

		foreach (var polygon in selection.SelectionPolygons) {
			for (int i = 0; i < polygon.Count; i++) {
				var a = polygon[i];
				var b = polygon[(i + 1) % polygon.Count];
				double distance_squared = DistanceToSegmentSquared (
					point,
					new PointD (a.X, a.Y),
					new PointD (b.X, b.Y));
				min_distance_squared = Math.Min (min_distance_squared, distance_squared);
			}
		}

		return Math.Sqrt (min_distance_squared) * document.Workspace.Scale;
	}

	private static double DistanceToSegmentSquared (PointD point, PointD a, PointD b)
	{
		double dx = b.X - a.X;
		double dy = b.Y - a.Y;
		double length_squared = dx * dx + dy * dy;

		double t = length_squared == 0
			? 0
			: Math.Clamp (((point.X - a.X) * dx + (point.Y - a.Y) * dy) / length_squared, 0, 1);

		return point.DistanceSquared (new PointD (a.X + t * dx, a.Y + t * dy));
	}

	protected override void OnStartTransform (Document document)
	{
		base.OnStartTransform (document);

		original_selection = document.Selection.Clone ();
		original_transform.InitMatrix (document.Layers.SelectionLayer.Transform);

		hist = new MovePixelsHistoryItem (Icon, Name, document);
		hist.TakeSnapshot (!document.Layers.ShowSelectionLayer);

		if (!document.Layers.ShowSelectionLayer) {
			// Copy the selection to the temp layer
			document.Layers.CreateSelectionLayer ();
			document.Layers.ShowSelectionLayer = true;
			// Use same BlendMode, Opacity and Visibility for SelectionLayer
			document.Layers.SelectionLayer.BlendMode = document.Layers.CurrentUserLayer.BlendMode;
			document.Layers.SelectionLayer.Opacity = document.Layers.CurrentUserLayer.Opacity;
			document.Layers.SelectionLayer.Hidden = document.Layers.CurrentUserLayer.Hidden;

			using Context selection_ctx = new (document.Layers.SelectionLayer.Surface);
			selection_ctx.AppendPath (document.Selection.SelectionPath);
			selection_ctx.FillRule = FillRule.EvenOdd;
			selection_ctx.SetSourceSurface (document.Layers.CurrentUserLayer.Surface, 0, 0);
			selection_ctx.Clip ();
			selection_ctx.Paint ();

			var surf = document.Layers.CurrentUserLayer.Surface;

			using Context surf_ctx = new (surf);
			surf_ctx.AppendPath (document.Selection.SelectionPath);
			surf_ctx.FillRule = FillRule.EvenOdd;
			surf_ctx.Operator = Cairo.Operator.Clear;
			surf_ctx.Fill ();
		}

		document.Workspace.Invalidate ();
	}

	protected override void OnUpdateTransform (Document document, Matrix transform)
	{
		base.OnUpdateTransform (document, transform);

		document.Selection = original_selection!.Transform (transform); // NRT - Set in OnStartTransform
		document.Selection.Visible = true;

		document.Layers.SelectionLayer.Transform.InitMatrix (original_transform);
		document.Layers.SelectionLayer.Transform.Multiply (transform);

		document.Workspace.Invalidate ();
	}

	protected override void OnFinishTransform (Document document, Matrix transform)
	{
		base.OnFinishTransform (document, transform);

		// Also transform the base selection used for the various select modes.
		var prev_selection = document.PreviousSelection;
		document.PreviousSelection = prev_selection.Transform (transform);

		if (hist != null)
			document.History.PushNewItem (hist);

		hist = null;
		original_selection = null;
		original_transform.InitIdentity ();
	}

	protected override void OnCommit (Document? document)
	{
		document?.FinishSelection ();
	}

	protected override void OnDeactivated (Document? document, BaseTool? newTool)
	{
		base.OnDeactivated (document, newTool);

		mouse_press = null;
		transform_started = false;

		document?.FinishSelection ();
	}
}
