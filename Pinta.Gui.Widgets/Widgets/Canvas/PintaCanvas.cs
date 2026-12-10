//
// PintaCanvas.cs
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
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Pinta.Core;

namespace Pinta.Gui.Widgets;

[GObject.Subclass<Gtk.Picture>]
internal sealed partial class PintaCanvas
{
	private CanvasRenderer cr = null!; // NRT - set by factory method
	private Document document = null!;
	private ICanvasGridService canvas_grid = null!;
	private IToolService tools = null!;
	private ISettingsService settings = null!;

	private uint queued_update_id = 0;

	private static readonly Gdk.Texture transparent_pattern_texture = CreateTransparentPatternTexture ();

	private Cairo.ImageSurface? canvas_surface;
	private Gdk.Texture? canvas_texture;
	private RectangleI? modified_area;

	private Gsk.Path? selection_path;
	private uint selection_animation_timer_id;
	private float selection_animation_dash_offset;

	private readonly CanvasResizeHandles resize_handles = new ();
	private readonly SelectionResizeHandles selection_resize_handles = new ();

	private PointD context_menu_press_point;

	[MemberNotNull (nameof (cr))]
	partial void Initialize ()
	{
		cr = new (
			PintaCore.LivePreview,
			PintaCore.Workspace,
			enableLivePreview: true,
			enableBackgroundPattern: false);

		// If there is additional space available, keep the image centered and prevent stretching.
		Hexpand = false;
		Halign = Gtk.Align.Center;
		Vexpand = false;
		Valign = Gtk.Align.Center;

		// A right click (without dragging) opens the context menu. Drags
		// with the right button still go to the tools (e.g. rotating the
		// selection); see OnContextMenuReleased.
		Gtk.GestureClick context_menu_gesture = Gtk.GestureClick.New ();
		context_menu_gesture.SetButton (Gdk.Constants.BUTTON_SECONDARY);
		context_menu_gesture.OnPressed += (_, args) => context_menu_press_point = new PointD (args.X, args.Y);
		context_menu_gesture.OnReleased += (_, args) => OnContextMenuReleased (args);
		AddController (context_menu_gesture);
	}

	/// <summary>
	/// NOTE: must call Configure() for dependency injection.
	/// </summary>
	public static new PintaCanvas New ()
	{
		PintaCanvas canvas = NewWithProperties ([]);
		return canvas;
	}

	internal void Configure (IToolService tools, Document document, ICanvasGridService canvasGrid, ISettingsService settings)
	{
		this.tools = tools;
		canvas_grid = canvasGrid;
		this.document = document;
		this.settings = settings;

		document.Workspace.ViewSizeChanged += OnViewSizeChanged;
		document.Workspace.CanvasInvalidated += OnCanvasInvalidated;
		document.SelectionChanged += (_, _) => QueueSelectionUpdate ();
		tools.ToolActivated += (_, _) => QueueUpdate ();
		settings.SettingChanged += OnSettingChanged;

		UpdateSelectionAnimation ();
	}

	// --- Canvas resize handles -------------------------------------------------
	//
	// The handles sit on the canvas edges/corners. Dragging one resizes the
	// canvas, with the size snapped to whole pixels. While dragging, a rubber
	// band previews the new canvas size; the resize is applied once on release
	// so that it produces a single undo step.

	internal bool IsCanvasResizing => resize_handles.IsDragging;

	internal Size ResizePreviewSize => resize_handles.PreviewSize;

	internal ResizeHandle HitTestCanvasResizeHandle (PointD view_point)
		=> CanvasResizeHandles.HitTest (document.Workspace.ViewSize, view_point);

	internal void BeginCanvasResize (ResizeHandle handle, PointD view_point)
	{
		resize_handles.Begin (handle, view_point, document.ImageSize);
		QueueUpdate ();
	}

	internal void UpdateCanvasResize (PointD view_point)
	{
		if (resize_handles.Update (view_point, document.Workspace.Scale))
			QueueUpdate ();
	}

	internal void CommitCanvasResize ()
	{
		Size new_size = resize_handles.PreviewSize;
		Anchor anchor = resize_handles.TargetAnchor;

		resize_handles.Cancel ();

		if (new_size != document.ImageSize)
			document.ResizeCanvas (new_size, anchor, null);

		QueueUpdate ();
	}

	internal void CancelCanvasResize ()
	{
		resize_handles.Cancel ();
		QueueUpdate ();
	}

	// --- Selection resize handles ---------------------------------------------
	//
	// These sit on the selection bounds and resize both the selection and the
	// pixels inside it. They are hidden while the current tool shows its own
	// handles (e.g. the selection tools' mask handles).

	internal bool IsSelectionResizing => selection_resize_handles.IsDragging;

	internal Size SelectionResizePreviewSize {
		get {
			RectangleD bounds = selection_resize_handles.PreviewBounds;
			return new Size (
				(int) Math.Round (bounds.Width),
				(int) Math.Round (bounds.Height));
		}
	}

	internal bool CanResizeSelection
		=> document.Selection.Visible
		   && document.Selection.SelectionPolygons.Count > 0
		   && (tools.CurrentTool is null || !tools.CurrentTool.Handles.Any (h => h.Active));

	internal ResizeHandle HitTestSelectionResizeHandle (PointD view_point)
		=> CanResizeSelection
			? SelectionResizeHandles.HitTest (document.Selection.GetBounds (), document.Workspace.Scale, view_point)
			: ResizeHandle.None;

	internal void BeginSelectionResize (ResizeHandle handle, PointD view_point)
	{
		selection_resize_handles.Begin (handle, view_point, document.Selection.GetBounds ());
		QueueUpdate ();
	}

	internal void UpdateSelectionResize (PointD view_point)
	{
		if (selection_resize_handles.Update (view_point, document.Workspace.Scale))
			QueueUpdate ();
	}

	internal void CommitSelectionResize ()
	{
		RectangleD new_bounds = selection_resize_handles.PreviewBounds;

		selection_resize_handles.Cancel ();

		document.ResizeSelection (new_bounds, ResamplingMode.Bicubic);

		QueueUpdate ();
	}

	internal void CancelSelectionResize ()
	{
		selection_resize_handles.Cancel ();
		QueueUpdate ();
	}

	/// <summary>
	/// Show a resize cursor when hovering a handle, and restore the default
	/// cursor otherwise.
	/// </summary>
	internal void UpdateResizeCursor (PointD view_point, bool dragging)
	{
		ResizeHandle handle = dragging
			? ResizeHandle.None
			: CanvasResizeHandles.HitTest (document.Workspace.ViewSize, view_point);

		if (handle == ResizeHandle.None)
			handle = HitTestSelectionResizeHandle (view_point);

		string? cursor_name = CanvasResizeHandles.GetCursorName (handle);

		Cursor = cursor_name is null
			? null
			: Gdk.Cursor.NewFromName (cursor_name, null);
	}

	/// <summary>
	/// Queue an update to the canvas texture.
	/// There can be multiple consecutive Invalidate() calls before a UI update, e.g.
	/// in the text tool, or undoing multiple history items.
	/// </summary>
	private void OnCanvasInvalidated (object? o, CanvasInvalidatedEventArgs e)
	{
		RectangleI rect = e.EntireSurface
			? new RectangleI (PointI.Zero, document.ImageSize)
			: e.Rectangle;

		// If an update is already queued, just extend the region to update.
		if (modified_area.HasValue) {
			modified_area = modified_area.Value.Union (rect);
			return;
		}

		modified_area = rect;
		QueueUpdate ();
	}

	/// <summary>
	/// Queue an update after a change to the document's selection.
	/// </summary>
	private void QueueSelectionUpdate (bool onlyDisplaySettings = false)
	{
		// Clear the cached selection path unless only the display
		// settings (e.g. the dash offset) have changed.
		if (!onlyDisplaySettings)
			selection_path = null;

		QueueUpdate ();
	}

	/// <summary>
	/// Queue an update to the widget's contents on the next UI update, e.g. after changes
	/// to the canvas contents or the selection.
	/// This is useful to avoid redundant work if there are multiple events that trigger
	/// changes to the document.
	/// </summary>
	private void QueueUpdate ()
	{
		if (queued_update_id > 0)
			return;

		queued_update_id = GLib.Functions.IdleAdd (GLib.Constants.PRIORITY_DEFAULT, () => {
			UpdateCanvas ();
			queued_update_id = 0;
			return false;
		});
	}

	/// <summary>
	/// Extra transparent space around the image, in view (device) pixels, so
	/// that the canvas resize handles can be drawn outside the image instead of
	/// covering its edge pixels. This must match the padding used when
	/// converting pointer coordinates in <see cref="CanvasWindow"/>.
	/// </summary>
	internal const double CanvasPadding = 12.0;

	/// <summary>
	/// Update the canvas after changes to the image.
	/// </summary>
	private void UpdateCanvas ()
	{
		Graphene.Rect canvasViewBounds = Graphene.Rect.Alloc ();
		Size viewSize = document.Workspace.ViewSize;
		canvasViewBounds.Init (0.0f, 0.0f, (float) viewSize.Width, (float) viewSize.Height);

		Gtk.Snapshot snapshot = Gtk.Snapshot.New ();

		// Reserve a transparent margin around the image so that handles drawn
		// on the image border are fully visible.
		float padding = (float) CanvasPadding;
		Graphene.Rect paddedBounds = Graphene.Rect.Alloc ();
		paddedBounds.Init (0.0f, 0.0f, (float) viewSize.Width + 2 * padding, (float) viewSize.Height + 2 * padding);
		snapshot.AppendColor (new Gdk.RGBA { Red = 0, Green = 0, Blue = 0, Alpha = 0 }, paddedBounds);
		snapshot.Translate (new Graphene.Point { X = padding, Y = padding });

		DrawTransparentBackground (snapshot, canvasViewBounds);
		DrawCanvasTexture (snapshot, modified_area, canvasViewBounds);
		DrawSelection (snapshot, canvasViewBounds);
		DrawHandles (snapshot, canvasViewBounds);
		resize_handles.Draw (snapshot, viewSize, document.Workspace.Scale);

		if (CanResizeSelection || selection_resize_handles.IsDragging)
			selection_resize_handles.Draw (snapshot, document.Selection.GetBounds (), document.Workspace.Scale);

		DrawCanvasGrid (snapshot, canvasViewBounds);
		DrawCanvasAxonometricGrid (snapshot, canvasViewBounds);

		// In the future, this would be cleaner to implement as a custom widget once gir.core supports virtual methods
		// (in particular, zooming might be easier when we have control over the size allocation)
		// For now, we just use a Gtk.Picture widget with a custom Gdk.Paintable for its contents.
		// The paintable's size must stay fixed at the padded canvas size: drawing that
		// extends beyond it (e.g. the resize preview) would otherwise enlarge the
		// paintable, and Gtk.Picture would scale and re-center the whole canvas.
		Graphene.Size paddedSize = new () {
			Width = (float) viewSize.Width + 2 * padding,
			Height = (float) viewSize.Height + 2 * padding,
		};
		Gdk.Paintable? paintable = snapshot.ToPaintable (paddedSize);
		if (paintable is not null)
			Paintable = paintable;
		else
			System.Console.WriteLine ("Failed to render snapshot for canvas");

		modified_area = null;
		QueueDraw ();
	}

	private static Gdk.Texture CreateTransparentPatternTexture () =>
		CairoExtensions.CreateTransparentBackgroundSurface (size: 16).ToTexture ();

	/// <summary>
	/// Draw the transparent checkerboard background by tiling a small pattern.
	/// </summary>
	private void DrawTransparentBackground (Gtk.Snapshot snapshot, Graphene.Rect canvasViewBounds)
	{
		snapshot.AppendRepeatingTexture (transparent_pattern_texture, canvasViewBounds);
	}

	private void DrawCanvasTexture (Gtk.Snapshot snapshot, RectangleI? modifiedArea, Graphene.Rect canvasViewBounds)
	{
		bool reRender = modifiedArea.HasValue || selection_resize_handles.IsDragging;

		// Update the texture if the canvas contents have changed.
		if (reRender) {
			// Compute the flattened image for the modified region.
			if (canvas_surface is null ||
			    canvas_surface.Width != document.ImageSize.Width ||
			    canvas_surface.Height != document.ImageSize.Height) {

				canvas_surface?.Dispose ();
				canvas_surface = CairoExtensions.CreateImageSurface (Cairo.Format.Argb32, document.ImageSize.Width, document.ImageSize.Height);

				canvas_texture?.Dispose ();
				canvas_texture = null;
			}

			// Note we are always rendering without scaling, since the scaling is applied when drawing the texture later.
			// TODO - in the future we could experiment with creating a separate texture per layer and using gtk_snapshot_push_blend() to blend on the GPU
			cr.Initialize (document.ImageSize, document.ImageSize);

			Cairo.ImageSurface? preview_surface = null;

			// While resizing a selection, render the selection's pixels
			// scaled to match the drag; this preview uses fast Bilinear
			// sampling, and the release re-render uses Bicubic.
			List<Layer> layers = selection_resize_handles.IsDragging
				? BuildSelectionResizePreviewLayers (out preview_surface)
				: document.Layers.GetLayersToPaint ().ToList ();

			cr.Render (
				layers,
				canvas_surface,
				offset: PointI.Zero,
				clipRect: selection_resize_handles.IsDragging ? null : modifiedArea);

			preview_surface?.Dispose ();

			Gdk.Texture? updateTexture = canvas_texture;
			Cairo.Region? updateRegion = (updateTexture is not null && !selection_resize_handles.IsDragging && modifiedArea.HasValue)
				? CairoExtensions.CreateRegion (modifiedArea.Value)
				: null;
			canvas_texture = canvas_surface.ToTexture (updateTexture, updateRegion);
		}

		if (canvas_texture is null)
			throw new InvalidOperationException ("Canvas was never invalidated!");

		// Scale to fit the view size (when zooming in or out).
		Gsk.ScalingFilter scalingFilter = (document.Workspace.Scale >= 1.0) ?
			Gsk.ScalingFilter.Nearest :
			Gsk.ScalingFilter.Linear;
		snapshot.AppendScaledTexture (canvas_texture, scalingFilter, canvasViewBounds);
	}

	private void DrawSelection (Gtk.Snapshot snapshot, Graphene.Rect canvasViewBounds)
	{
		if (!document.Selection.Visible)
			return;

		bool fillSelection = tools.CurrentTool?.IsSelectionTool ?? false;

		bool selection_resizing = selection_resize_handles.IsDragging;
		Gsk.Path path = selection_resizing
			? BuildSelectionPath (CreateSelectionResizeGeometry ().NewSelection)
			: GetSelectionPath ();

		snapshot.Save ();
		snapshot.PushClip (canvasViewBounds);

		// Scale the selection path up to the view size.
		// Note the outline width (below) remains at a constant size.
		float scale = (float) document.Workspace.Scale;
		snapshot.Scale (scale, scale);

		if (fillSelection) {
			Gdk.RGBA fillColor = new () { Red = 0.7f, Green = 0.8f, Blue = 0.9f, Alpha = 0.2f };
			snapshot.AppendFill (path, Gsk.FillRule.EvenOdd, fillColor);
		}

		// Draw a white line first so it shows up on dark backgrounds
		Gsk.Stroke stroke = Gsk.Stroke.New (lineWidth: 1.0f / scale);
		Gdk.RGBA white = new () { Red = 1, Green = 1, Blue = 1, Alpha = 1 };
		snapshot.AppendStroke (path, stroke, white);

		// Draw a black dashed line over the white line
		float dashOffset = selection_animation_dash_offset / scale;
		stroke.SetDash ([2.0f / scale, 4.0f / scale]);
		stroke.SetDashOffset (dashOffset);
		Gdk.RGBA black = new () { Red = 0, Green = 0, Blue = 0, Alpha = 1 };
		snapshot.AppendStroke (path, stroke, black);

		snapshot.Pop ();
		snapshot.Restore ();
	}

	private Gsk.Path GetSelectionPath ()
	{
		if (selection_path is null)
			selection_path = BuildSelectionPath (document.Selection);

		return selection_path;
	}

	private static Gsk.Path BuildSelectionPath (DocumentSelection selection)
	{
		Gsk.PathBuilder pathBuilder = Gsk.PathBuilder.New ();
		pathBuilder.AddCairoPath (selection.SelectionPath);
		return pathBuilder.ToPath ();
	}

	private List<Layer> BuildSelectionResizePreviewLayers (out Cairo.ImageSurface preview_surface)
	{
		List<Layer> layers = document.Layers.GetLayersToPaint ().ToList ();

		bool floating = document.Layers.ShowSelectionLayer;
		Layer source = floating ? document.Layers.SelectionLayer : document.Layers.CurrentUserLayer;

		// The preview surface already has any floating transform baked in,
		// so the preview layer must not apply it again.
		Document.SelectionResizeGeometry geometry = CreateSelectionResizeGeometry ();

		preview_surface = document.CreateResizedSelectionSurface (
			geometry,
			source => CairoExtensions.ResizeSurface (
				source,
				new Size (geometry.NewRect.Width, geometry.NewRect.Height),
				ResamplingMode.Bilinear));

		Layer preview_layer = new (preview_surface) {
			BlendMode = source.BlendMode,
			Hidden = false,
			Opacity = source.Opacity,
			Transform = floating ? CairoExtensions.CreateIdentityMatrix () : source.Transform.Clone (),
		};

		int index = layers.FindIndex (layer => layer == source);
		if (index >= 0)
			layers[index] = preview_layer;
		else
			layers.Insert (0, preview_layer);

		return layers;
	}

	private Document.SelectionResizeGeometry CreateSelectionResizeGeometry ()
		=> Document.CreateSelectionResizeGeometry (document.Selection, selection_resize_handles.PreviewBounds);

	// --- Context menu ---------------------------------------------------------

	private void OnContextMenuReleased (Gtk.GestureClick.ReleasedSignalArgs args)
	{
		PointD release_point = new (args.X, args.Y);

		// Only a click opens the menu; a right-button drag (e.g. rotating
		// the selection) must not.
		if (release_point.DistanceSquared (context_menu_press_point) > 25)
			return;

		ShowContextMenu (release_point);
	}

	private void ShowContextMenu (PointD point)
	{
		ActionManager actions = PintaCore.Actions;
		bool selection_visible = document.Selection.Visible;

		Gtk.Box menu_box = Gtk.Box.New (Gtk.Orientation.Vertical, 2);
		menu_box.AddCssClass ("context-menu");
		menu_box.MarginStart = 6;
		menu_box.MarginEnd = 6;
		menu_box.MarginTop = 6;
		menu_box.MarginBottom = 6;
		menu_box.WidthRequest = 270;

		Gtk.Popover? popover = null;

		Gtk.Button CreateButton (string label, string? icon_name, string? shortcut_text, Action on_clicked)
		{
			Gtk.Box content = Gtk.Box.New (Gtk.Orientation.Horizontal, 10);

			if (icon_name is not null) {
				Gtk.Image icon = Gtk.Image.NewFromIconName (icon_name);
				icon.PixelSize = 16;
				content.Append (icon);
			}

			Gtk.Label label_widget = Gtk.Label.New (label);
			label_widget.Xalign = 0.0f;
			label_widget.Hexpand = true;
			content.Append (label_widget);

			if (shortcut_text is not null) {
				Gtk.Label shortcut_widget = Gtk.Label.New (shortcut_text);
				shortcut_widget.AddCssClass ("dim-label");
				content.Append (shortcut_widget);
			}

			Gtk.Button button = Gtk.Button.New ();
			button.Child = content;
			button.Halign = Gtk.Align.Fill;
			button.SetCssClasses (["flat"]);
			button.OnClicked += (_, _) => on_clicked ();
			return button;
		}

		Gtk.Button CreateCommandButton (string label, Command command, string? accel = null)
		{
			string? shortcut = accel ?? (command.Shortcuts.IsEmpty ? null : command.Shortcuts[0]);

			Gtk.Button button = CreateButton (
				label,
				command.IconName,
				shortcut is null ? null : FormatShortcut (shortcut),
				() => {
					popover?.Popdown ();
					command.Activate ();
				});
			button.Sensitive = command.Sensitive;
			return button;
		}

		void AddSubmenu (string label, string icon_name, params (string item_label, Command command)[] entries)
		{
			Gtk.Popover? submenu = null;
			Gtk.Button? header = null;

			header = CreateButton (label, icon_name, null, () => {
				if (submenu is null) {
					Gtk.Box submenu_box = Gtk.Box.New (Gtk.Orientation.Vertical, 2);
					submenu_box.AddCssClass ("context-menu");
					submenu_box.MarginStart = 6;
					submenu_box.MarginEnd = 6;
					submenu_box.MarginTop = 6;
					submenu_box.MarginBottom = 6;
					submenu_box.WidthRequest = 270;

					foreach ((string item_label, Command command) in entries) {
						string? shortcut = command.Shortcuts.IsEmpty ? null : command.Shortcuts[0];

						Gtk.Button entry = CreateButton (
							item_label,
							command.IconName,
							shortcut is null ? null : FormatShortcut (shortcut),
							() => {
								submenu?.Popdown ();
								popover?.Popdown ();
								command.Activate ();
							});
						entry.Sensitive = command.Sensitive;
						submenu_box.Append (entry);
					}

					submenu = Gtk.Popover.New ();
					submenu.Child = submenu_box;
					submenu.Position = Gtk.PositionType.Right;
					submenu.SetParent (header!);
				}

				submenu.Popup ();
			});

			Gtk.Image chevron = Gtk.Image.NewFromIconName ("pan-end-symbolic");
			chevron.PixelSize = 16;
			((Gtk.Box) header!.Child!).Append (chevron);

			menu_box.Append (header!);
		}

		menu_box.Append (CreateCommandButton ("Cut", actions.Edit.Cut));
		menu_box.Append (CreateCommandButton ("Copy", actions.Edit.Copy));
		menu_box.Append (CreateCommandButton ("Copy Merged", actions.Edit.CopyMerged));
		menu_box.Append (CreateCommandButton ("Paste", actions.Edit.Paste));
		menu_box.Append (Gtk.Separator.New (Gtk.Orientation.Horizontal));

		menu_box.Append (CreateCommandButton ("Crop", actions.Image.CropToSelection));
		menu_box.Append (CreateCommandButton ("Select all", actions.Edit.SelectAll));
		menu_box.Append (CreateCommandButton ("Invert selection", actions.Edit.InvertSelection));
		menu_box.Append (CreateCommandButton ("Delete", actions.Edit.EraseSelection));
		menu_box.Append (Gtk.Separator.New (Gtk.Orientation.Horizontal));

		// Rotate and Flip act on the selection when one is active, and on
		// the whole image otherwise (like the ribbon buttons).
		AddSubmenu (
			"Rotate",
			Resources.Icons.ImageRotate90CW,
			("Rotate 90° Clockwise", selection_visible ? actions.Edit.RotateSelectionCW : actions.Image.RotateCW),
			("Rotate 90° Counter-Clockwise", selection_visible ? actions.Edit.RotateSelectionCCW : actions.Image.RotateCCW),
			("Rotate 180°", selection_visible ? actions.Edit.RotateSelection180 : actions.Image.Rotate180));

		AddSubmenu (
			"Flip",
			Resources.Icons.ImageFlipHorizontal,
			("Flip Horizontal", selection_visible ? actions.Edit.FlipSelectionHorizontal : actions.Image.FlipHorizontal),
			("Flip Vertical", selection_visible ? actions.Edit.FlipSelectionVertical : actions.Image.FlipVertical));

		menu_box.Append (CreateCommandButton (
			"Resize",
			selection_visible ? actions.Edit.ResizeSelection : actions.Image.Resize,
			accel: "<Primary>R"));

		Command? invert_colors = actions.Adjustments.Actions.FirstOrDefault (a => a.Name == "InvertColorsEffect");
		if (invert_colors is not null) {
			menu_box.Append (Gtk.Separator.New (Gtk.Orientation.Horizontal));
			menu_box.Append (CreateCommandButton ("Invert Colors", invert_colors));
		}

		popover = Gtk.Popover.New ();
		popover.Child = menu_box;

		// Parent to the viewport rather than the canvas itself: the canvas
		// widget is only as tall as the image, which would clip the menu.
		Gtk.Widget parent = GetParent () ?? this;
		popover.SetParent (parent);

		PointD parent_point = point;
		if (parent != this)
			this.TranslateCoordinates (parent, point, out parent_point);

		popover.PointingTo = new Gdk.Rectangle {
			X = (int) parent_point.X,
			Y = (int) parent_point.Y,
			Width = 1,
			Height = 1,
		};
		popover.Popup ();
	}

	private static string FormatShortcut (string shortcut)
	{
		// "<Primary><Shift>N" -> "Ctrl+Shift+N"; "Delete" stays "Delete".
		List<string> parts = [];
		foreach (string token in shortcut.Split ('>', StringSplitOptions.RemoveEmptyEntries)) {
			parts.Add (token.TrimStart ('<') switch {
				"Primary" or "Control" => "Ctrl",
				"Shift" => "Shift",
				"Alt" => "Alt",
				"Super" => "Super",
				var key => key,
			});
		}

		return string.Join ("+", parts);
	}

	private void DrawHandles (Gtk.Snapshot snapshot, Graphene.Rect canvasViewBounds)
	{
		BaseTool? tool = tools.CurrentTool;
		if (tool is null)
			return;

		snapshot.PushClip (canvasViewBounds);

		foreach (IToolHandle control in tool.Handles.Where (c => c.Active)) {
			control.Draw (snapshot);
		}

		snapshot.Pop ();
	}

	private void DrawCanvasGrid (Gtk.Snapshot snapshot, Graphene.Rect canvasViewBounds)
	{
		if (!ShouldShowCanvasGrid ())
			return;

		Gsk.Path gridPath = BuildCanvasGridPath ();

		snapshot.PushClip (canvasViewBounds);
		snapshot.Save ();

		// Scale the selection path up to the view size.
		float scale = (float) document.Workspace.Scale;
		snapshot.Scale (scale, scale);

		// Draw as a dotted line (every other pixel) to have a more subtle appearance.
		Gsk.Stroke stroke = Gsk.Stroke.New (lineWidth: 1.0f / scale);
		stroke.SetDash ([1.0f / scale, 1.0f / scale]);

		Gdk.RGBA color = new () { Red = 0, Green = 0, Blue = 0, Alpha = 1 };
		snapshot.AppendStroke (gridPath, stroke, color);

		snapshot.Restore ();
		snapshot.Pop ();
	}

	private Gsk.Path BuildCanvasGridPath ()
	{
		int cellHeight = canvas_grid.CellHeight;
		int cellWidth = canvas_grid.CellWidth;
		int imageHeight = document.ImageSize.Height;
		int imageWidth = document.ImageSize.Width;

		Gsk.PathBuilder pathBuilder = Gsk.PathBuilder.New ();
		// Add horizontal lines.
		for (int y = 0; y < imageHeight; y += cellHeight) {
			pathBuilder.MoveTo (0, y);
			pathBuilder.LineTo (imageWidth, y);
		}

		// Add vertical lines.
		for (int x = 0; x < imageWidth; x += cellWidth) {
			pathBuilder.MoveTo (x, 0);
			pathBuilder.LineTo (x, imageHeight);
		}

		return pathBuilder.ToPath ();
	}

	/// <summary>
	/// The grid should be drawn if it is enabled and we're zoomed in far enough.
	/// </summary>
	private bool ShouldShowCanvasGrid ()
	{
		if (!canvas_grid.ShowGrid)
			return false;

		const int MIN_GRID_LINE_DISTANCE = 5;

		int cellHeight = canvas_grid.CellHeight;
		int cellWidth = canvas_grid.CellWidth;

		int minCanvasDistance = Math.Min (cellHeight, cellWidth);
		int minViewDistance = (int) Math.Ceiling (minCanvasDistance * document.Workspace.Scale);

		return minViewDistance >= MIN_GRID_LINE_DISTANCE;
	}

	private void DrawCanvasAxonometricGrid (Gtk.Snapshot snapshot, Graphene.Rect canvasViewBounds)
	{
		if (!ShouldShowCanvasAxonometricGrid ())
			return;

		Gsk.Path gridPath = BuildCanvasAxonometricGridPath ();

		snapshot.PushClip (canvasViewBounds);
		snapshot.Save ();

		// Scale the selection path up to the view size.
		float scale = (float) document.Workspace.Scale;
		snapshot.Scale (scale, scale);

		// Draw as a dotted line (every other pixel) to have a more subtle appearance.
		Gsk.Stroke stroke = Gsk.Stroke.New (lineWidth: 1.0f / scale);
		stroke.SetDash ([1.0f / scale, 1.0f / scale]);

		Gdk.RGBA color = new () { Red = 0, Green = 0, Blue = 0, Alpha = 1 };
		snapshot.AppendStroke (gridPath, stroke, color);

		snapshot.Restore ();
		snapshot.Pop ();
	}

	private Gsk.Path BuildCanvasAxonometricGridPath ()
	{
		int axonometricWidth = canvas_grid.AxonometricWidth;
		double angleRadians = canvas_grid.AxonometricAngle.ToRadians ().Radians;
		double tanAngle = Math.Tan (angleRadians);
		int imageHeight = document.ImageSize.Height;
		int imageWidth = document.ImageSize.Width;

		Gsk.PathBuilder pathBuilder = Gsk.PathBuilder.New ();

		// Ascending diagonal lines
		double verticalSpacing = 2 * axonometricWidth * tanAngle;
		double maxStartY = imageWidth * tanAngle + imageHeight;
		for (double s = 0; s < maxStartY; s += verticalSpacing) {
			float xEnd = (float) (s / tanAngle);
			pathBuilder.MoveTo (0, (float) s);
			pathBuilder.LineTo (xEnd, 0);
		}

		// Descending diagonal lines
		int horizontalSpacing = 2 * axonometricWidth;
		double horizontalExtent = imageHeight / tanAngle;
		double startX = -Math.Ceiling (horizontalExtent / horizontalSpacing) * horizontalSpacing;
		for (double x = startX; x < imageWidth; x += horizontalSpacing) {
			pathBuilder.MoveTo ((float) x, 0);
			pathBuilder.LineTo ((float) (x + imageHeight / tanAngle), imageHeight);
		}

		// Vertical lines.
		for (int i = 0; i < imageWidth; i += axonometricWidth) {
			pathBuilder.MoveTo (i, 0);
			pathBuilder.LineTo (i, imageHeight);
		}

		return pathBuilder.ToPath ();
	}

	/// <summary>
	/// The axonometric grid should be drawn if it is enabled and we're zoomed in far enough.
	/// </summary>
	private bool ShouldShowCanvasAxonometricGrid ()
	{
		if (!canvas_grid.ShowAxonometricGrid)
			return false;

		if (canvas_grid.AxonometricAngle.Degrees <= 0)
			return false;

		if (canvas_grid.AxonometricAngle.Degrees >= 90)
			return false;

		const int MIN_GRID_LINE_DISTANCE = 5;

		int minCanvasDistance = canvas_grid.AxonometricWidth;
		int minViewDistance = (int) Math.Ceiling (minCanvasDistance * document.Workspace.Scale);

		return minViewDistance >= MIN_GRID_LINE_DISTANCE;
	}

	/// <summary>
	/// Update the widget's size when the image size has changed, or e.g. zooming in.
	/// </summary>
	private void OnViewSizeChanged (object? o, System.EventArgs args)
	{
		Size viewSize = document.Workspace.ViewSize;

		// The request must match the rendered paintable exactly, which includes
		// the transparent margin around the image (see UpdateCanvas ()). With a
		// smaller request, GtkPicture shrinks and centres its content to fit the
		// allocation, so the image would drift away from the position the
		// pointer-coordinate conversion assumes.
		int padding = (int) CanvasPadding;
		SetSizeRequest (viewSize.Width + 2 * padding, viewSize.Height + 2 * padding);
	}

	#region Selection outline animation
	private bool SelectionAnimationTick ()
	{
		// Note: using ActiveDocumentOrDefault in case the callback is invoked after closing the document.
		if (PintaCore.Workspace.ActiveDocumentOrDefault != document || !document.Selection.Visible)
			return true;

		selection_animation_dash_offset -= 1f;
		if (selection_animation_dash_offset < 0f)
			selection_animation_dash_offset += 6f;

		QueueSelectionUpdate (onlyDisplaySettings: true);
		return true;
	}

	private void OnSettingChanged (object? sender, SettingChangedEventArgs e)
	{
		if (e.Key != SettingNames.CANVAS_SELECTION_ANIMATED)
			return;

		UpdateSelectionAnimation ();
	}

	/// <summary>
	/// Enable or disable the selection outline animation callback based on the user's preference.
	/// </summary>
	private void UpdateSelectionAnimation ()
	{
		bool enable = settings.GetSetting (SettingNames.CANVAS_SELECTION_ANIMATED, SettingDefaults.CANVAS_SELECTION_ANIMATED);

		if (enable && selection_animation_timer_id == 0) {
			selection_animation_timer_id = GLib.Functions.TimeoutAdd (GLib.Constants.PRIORITY_DEFAULT, 80, SelectionAnimationTick);
		} else if (!enable && selection_animation_timer_id > 0) {
			GLib.Source.Remove (selection_animation_timer_id);
			selection_animation_timer_id = 0;
		}
	}
	#endregion

	public override void Dispose ()
	{
		// Remove the animation event handler to avoid leaks
		GLib.Source.Remove (selection_animation_timer_id);

		base.Dispose ();
	}
}
