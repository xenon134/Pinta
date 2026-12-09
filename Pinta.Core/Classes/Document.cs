//
// Document.cs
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
using System.Threading.Tasks;
using Cairo;

namespace Pinta.Core;

// The differentiation between Document and DocumentWorkspace is
// somewhat arbitrary.  In general:
// Document - Data about the image itself
// Workspace - Data about Pinta's state for the image
public sealed class Document
{
	private string display_name = string.Empty;
	private Gio.File? file = null;

	private bool is_dirty;

	private DocumentSelection selection = null!; // NRT - Set by constructor via Selection property
	public DocumentSelection Selection {
		get => selection;
		set {
			selection = value;

			// Listen for any changes to this selection.
			selection.SelectionModified += (_, _) => OnSelectionChanged ();

			// Notify listeners that our selection has been modified.
			OnSelectionChanged ();
		}
	}

	public DocumentSelection PreviousSelection { get; set; }

	private static int name_counter = 1;

	public Document (ActionManager actions, ToolManager tools, WorkspaceManager workspace, Size size)
		: this (actions, tools, workspace, size, null, null)
	{ }

	private readonly ActionManager actions;
	private readonly ToolManager tools;
	private readonly WorkspaceManager workspace;
	public Document (
		ActionManager actions,
		ToolManager tools,
		WorkspaceManager workspace,
		Size size,
		Gio.File? file,
		string? fileType)
	{
		// --- Mandatory fields

		PreviousSelection = new ();
		Selection = new DocumentSelection ();

		Layers = new DocumentLayers (tools, this);
		Workspace = new DocumentWorkspace (actions, this);
		IsDirty = false;
		HasBeenSavedInSession = false;
		ImageSize = size;

		this.actions = actions;
		this.tools = tools;
		this.workspace = workspace;

		// --- Post-initialization

		if (file is not null) {

			if (string.IsNullOrEmpty (fileType))
				throw new ArgumentNullException ($"nameof{fileType} must contain value.");

			File = file;
			FileType = fileType;
		} else
			DisplayName = Translations.GetString ("Unsaved Image {0}", name_counter++);

		Workspace.ViewSize = size;

		ResetSelectionPaths ();
	}

	/// <summary>
	/// Just the file name, like "dog.jpg".
	/// If HasFile is false, this may be something like "Unsaved image 1".
	/// </summary>
	public string DisplayName {
		get => display_name;
		set {
			display_name = value;
			OnRenamed ();
		}
	}

	/// <summary>
	/// File type of the image, if File is not null. This is an extensions, e.g. "png" or "ora".
	/// This cannot necessarily be derived from the file name's extension (e.g. when opening
	/// a file with no extension or an incorrect extension) so it's easiest to record
	/// the file type used when opening the image.
	/// </summary>
	public string? FileType { get; set; }

	/// <summary>
	/// Identifier for the file location on disk.
	/// </summary>
	public Gio.File? File {
		get => file;
		set {
			file = value;
			DisplayName = file?.GetDisplayName () ?? string.Empty;
		}
	}

	/// <summary>
	/// Whether the document is associated with a file on disk.
	/// </summary>
	public bool HasFile => file is not null;

	/// Whether or not the document has been saved to the file that it is currently associated with in the
	/// current session. This should be false if the Document has not yet been saved, if it was just loaded into
	/// Pinta from a file, or if the user just clicked Save As.
	public bool HasBeenSavedInSession { get; set; }

	public DocumentHistory History => Workspace.History;

	private Size image_size;

	/// <summary>
	/// The size of the image, in pixels. Changing this raises
	/// <see cref="ImageSizeChanged"/>.
	/// </summary>
	public Size ImageSize {
		get => image_size;
		set {
			if (image_size == value)
				return;

			image_size = value;
			ImageSizeChanged?.Invoke (this, EventArgs.Empty);
		}
	}

	public bool IsDirty {
		get => is_dirty;
		set {
			if (is_dirty == value) return;
			is_dirty = value;
			OnIsDirtyChanged ();
		}
	}

	public DocumentLayers Layers { get; }

	public DocumentWorkspace Workspace { get; }

	public delegate void LayerCloneEvent ();

	public RectangleI ClampToImageSize (RectangleI r)
	{
		int x = Math.Clamp (r.X, 0, ImageSize.Width);
		int y = Math.Clamp (r.Y, 0, ImageSize.Height);
		int width = Math.Min (r.Width, ImageSize.Width - x);
		int height = Math.Min (r.Height, ImageSize.Height - y);
		return new (x, y, width, height);
	}

	public PointD ClampToImageSize (PointD p)
		=> new (
			Math.Clamp (p.X, 0, ImageSize.Width),
			Math.Clamp (p.Y, 0, ImageSize.Height)
		);

	/// <summary>
	/// Sets File to null while keeping the DisplayName the same.
	/// This will force the user to choose a new filename when saving (i.e. "Save As").
	/// </summary>
	public void ClearFileReference ()
	{
		string name = DisplayName;
		File = null;
		FileType = null;
		DisplayName = name;
	}

	// Clean up any native resources we had
	public void Close ()
	{
		Layers.Close ();
		Workspace.History.Clear ();
	}

	public Context CreateClippedContext ()
	{
		Context g = new (Layers.CurrentUserLayer.Surface);
		Selection.Clip (g);
		return g;
	}

	public Context CreateClippedToolContext ()
	{
		Context g = new (Layers.ToolLayer.Surface);
		Selection.Clip (g);
		return g;
	}

	public void FinishSelection ()
	{
		// We don't have an uncommitted layer, abort
		if (!Layers.ShowSelectionLayer)
			return;

		FinishPixelsHistoryItem hist = new ();

		hist.TakeSnapshot ();

		Layer layer = Layers.SelectionLayer;

		using Context g = new (Layers.CurrentUserLayer.Surface);
		selection.Clip (g);
		layer.DrawWithOperator (g, Operator.Source, opacity: 1.0, transform: true);

		Layers.DestroySelectionLayer ();
		Workspace.Invalidate ();

		Workspace.History.PushNewItem (hist);
	}

	// Flip image horizontally
	public void FlipImageHorizontal ()
	{
		foreach (var layer in Layers.UserLayers)
			layer.FlipHorizontal ();

		Workspace.Invalidate ();
	}

	// Flip image vertically
	public void FlipImageVertical ()
	{
		foreach (var layer in Layers.UserLayers)
			layer.FlipVertical ();

		Workspace.Invalidate ();
	}

	/// <summary>
	/// Gets the final pixel color for the given point, taking layers, opacity, and blend modes into account.
	/// </summary>
	public ColorBgra GetComputedPixel (PointI position)
	{
		using ImageSurface dst = CairoExtensions.CreateImageSurface (
			Format.Argb32,
			1,
			1);

		using Context g = new (dst);

		foreach (var layer in Layers.GetLayersToPaint ()) {

			Color color = layer.Surface.GetColorBgra (position).ToCairoColor ();

			g.SetBlendMode (layer.BlendMode);
			g.SetSourceColor (color);

			g.Rectangle (dst.GetBounds ().ToDouble ());
			g.PaintWithAlpha (layer.Opacity);
		}

		return dst.GetColorBgra (PointI.Zero);
	}

	public ImageSurface GetFlattenedImage (bool clip_to_selection = false) => Layers.GetFlattenedImage (clip_to_selection);

	/// <param name="canvasOnly">false for the whole selection, true for the part only on our canvas</param>
	public RectangleI GetSelectedBounds (bool canvasOnly)
	{
		RectangleI bounds = Selection.GetBounds ().ToInt ();

		if (canvasOnly)
			bounds = ClampToImageSize (bounds);

		return bounds;
	}

	public void ResetSelectionPaths ()
	{
		RectangleD rect = new (0, 0, ImageSize.Width, ImageSize.Height);
		Selection.CreateRectangleSelection (rect);
		PreviousSelection.CreateRectangleSelection (rect);
		Selection.Visible = false;
		PreviousSelection.Visible = false;
	}

	/// <summary>
	/// Resizes the canvas.
	/// </summary>
	/// <param name="width">The new width of the canvas.</param>
	/// <param name="height">The new height of the canvas.</param>
	/// <param name="anchor">Direction in which to adjust the canvas</param>
	/// <param name='compoundAction'>
	/// Optionally, the history item for resizing the canvas can be added to
	/// a CompoundHistoryItem if it is part of a larger action (e.g. pasting an image).
	/// </param>
	public void ResizeCanvas (
		Size newSize,
		Anchor anchor,
		CompoundHistoryItem? compoundAction)
	{
		if (ImageSize == newSize)
			return;

		tools.Commit ();

		ResizeHistoryItem hist = new (workspace, ImageSize) {
			Icon = Resources.Icons.ImageResizeCanvas,
			Text = Translations.GetString ("Resize Canvas"),
		};

		hist.StartSnapshotOfImage ();

		double scale = Workspace.Scale;

		ImageSize = newSize;

		foreach (var layer in Layers.UserLayers)
			layer.ResizeCanvas (newSize, anchor);

		hist.FinishSnapshotOfImage ();

		if (compoundAction is not null)
			compoundAction.Push (hist);
		else
			Workspace.History.PushNewItem (hist);

		ResetSelectionPaths ();

		Workspace.Scale = scale;
	}

	public void ResizeImage (
		Size newSize,
		ResamplingMode resamplingMode)
	{
		if (ImageSize == newSize)
			return;

		tools.Commit ();

		ResizeHistoryItem hist = new (workspace, ImageSize);

		hist.StartSnapshotOfImage ();

		double scale = Workspace.Scale;

		ImageSize = newSize;

		foreach (var layer in Layers.UserLayers)
			layer.Resize (newSize, resamplingMode);

		hist.FinishSnapshotOfImage ();

		Workspace.History.PushNewItem (hist);

		ResetSelectionPaths ();

		Workspace.Scale = scale;
		actions.View.UpdateCanvasScale ();
	}

	/// <summary>
	/// Resizes the pixels inside the selection, and updates the selection
	/// to the new bounds. See <see cref="ApplySelectionTransform"/>.
	/// </summary>
	/// <param name="newBounds">Where the resized selection should end up.</param>
	/// <param name="resamplingMode">Filter used to scale the selected pixels.</param>
	public void ResizeSelection (RectangleD newBounds, ResamplingMode resamplingMode)
	{
		if (!Selection.Visible)
			return;

		RectangleD oldBounds = Selection.GetBounds ();
		if (oldBounds.Width < 1 || oldBounds.Height < 1)
			return;

		// No-op if nothing would change.
		SelectionResizeGeometry geometry = CreateSelectionResizeGeometry (Selection, newBounds);
		if (geometry.OldRect == geometry.NewRect)
			return;

		// Floating pixels must stay on the SelectionLayer: committing the
		// current tool would merge them into the user layer. Otherwise,
		// flush pending tool work into the current layer first.
		if (!Layers.ShowSelectionLayer) {
			tools.Commit ();

			geometry = CreateSelectionResizeGeometry (Selection, newBounds);
			if (geometry.OldRect == geometry.NewRect)
				return;
		}

		Size newSize = new (geometry.NewRect.Width, geometry.NewRect.Height);

		ApplySelectionTransform (
			geometry,
			source => CairoExtensions.ResizeSurface (source, newSize, resamplingMode),
			Resources.Icons.ImageResize,
			Translations.GetString ("Resize Selection"));
	}

	/// <summary>
	/// Flips or rotates (by a multiple of 90 degrees) the pixels inside the
	/// selection. See <see cref="ApplySelectionTransform"/>. The selection
	/// follows the transformed bounds, centered on its previous bounds.
	/// </summary>
	public void TransformSelection (SelectionTransform transform)
	{
		if (!Selection.Visible)
			return;

		RectangleD oldBounds = Selection.GetBounds ();
		if (oldBounds.Width < 1 || oldBounds.Height < 1)
			return;

		SelectionResizeGeometry geometry = CreateSelectionTransformGeometry (Selection, transform);

		if (!Layers.ShowSelectionLayer) {
			tools.Commit ();

			geometry = CreateSelectionTransformGeometry (Selection, transform);
		}

		(string icon, string text) = transform switch {
			SelectionTransform.FlipHorizontal => (Resources.Icons.ImageFlipHorizontal, Translations.GetString ("Flip Selection Horizontal")),
			SelectionTransform.FlipVertical => (Resources.Icons.ImageFlipVertical, Translations.GetString ("Flip Selection Vertical")),
			SelectionTransform.RotateCW => (Resources.Icons.ImageRotate90CW, Translations.GetString ("Rotate Selection 90° Clockwise")),
			SelectionTransform.RotateCCW => (Resources.Icons.ImageRotate90CCW, Translations.GetString ("Rotate Selection 90° Counter-Clockwise")),
			SelectionTransform.Rotate180 => (Resources.Icons.ImageRotate180, Translations.GetString ("Rotate Selection 180°")),
			_ => throw new ArgumentOutOfRangeException (nameof (transform)),
		};

		ApplySelectionTransform (
			geometry,
			source => PermuteSelectionPixels (source, transform),
			icon,
			text);
	}

	/// <summary>
	/// Applies a pixel transform to the selection on the SelectionLayer,
	/// lifting the pixels from the user layer first if they are not
	/// already floating (like the move tool). The result stays floating,
	/// on a surface covering both the old and new bounds, so pixels
	/// outside the canvas are preserved. One undo step. The geometry
	/// must be current (any tool commitment must already have happened).
	/// </summary>
	private void ApplySelectionTransform (
		SelectionResizeGeometry geometry,
		Func<ImageSurface, ImageSurface> transformPixels,
		string icon,
		string text)
	{
		bool was_floating = Layers.ShowSelectionLayer;

		MovePixelsHistoryItem history = new (icon, text, this);
		history.TakeSnapshot (lift: !was_floating);

		// Render the selected pixels onto a surface covering the old and
		// new bounds, which may extend past the canvas. The SelectionLayer
		// transform below maps the surface back to canvas coordinates.
		RectangleI cover = geometry.OldRect.Union (geometry.NewRect);
		PointI origin = cover.Location;

		ImageSurface surface = RenderSelectionPixels (cover, copy_from_user_layer: !was_floating);

		if (!was_floating) {
			// Lift like the move tool: the pixels now live on the
			// SelectionLayer, so clear them from the user layer.
			Layers.CreateSelectionLayer ();
			Layers.SelectionLayer.BlendMode = Layers.CurrentUserLayer.BlendMode;
			Layers.SelectionLayer.Opacity = Layers.CurrentUserLayer.Opacity;
			Layers.SelectionLayer.Hidden = Layers.CurrentUserLayer.Hidden;

			using Context g = new (Layers.CurrentUserLayer.Surface);
			g.AppendPath (Selection.SelectionPath);
			g.FillRule = FillRule.EvenOdd;
			g.Operator = Operator.Clear;
			g.Fill ();
		}

		// Transform in surface coordinates.
		Matrix to_surface = CairoExtensions.CreateMatrix (1, 0, 0, 1, -origin.X, -origin.Y);
		DocumentSelection shifted_selection = Selection.Transform (to_surface);
		DocumentSelection shifted_new_selection = geometry.NewSelection.Transform (to_surface);

		TransformSelectionPixels (
			surface,
			shifted_selection,
			new RectangleI (geometry.OldRect.X - origin.X, geometry.OldRect.Y - origin.Y, geometry.OldRect.Width, geometry.OldRect.Height),
			new RectangleI (geometry.NewRect.X - origin.X, geometry.NewRect.Y - origin.Y, geometry.NewRect.Width, geometry.NewRect.Height),
			shifted_new_selection,
			transformPixels);

		Layers.SelectionLayer.Surface = surface;
		Layers.SelectionLayer.Transform = CairoExtensions.CreateMatrix (1, 0, 0, 1, origin.X, origin.Y);
		Layers.ShowSelectionLayer = true;

		DocumentSelection resized_selection = geometry.NewSelection;
		resized_selection.Visible = true;
		Selection = resized_selection;
		PreviousSelection = PreviousSelection.Transform (geometry.Transform);

		Workspace.History.PushNewItem (history);

		Workspace.Invalidate ();
	}

	/// <summary>
	/// Renders the currently selected pixels (from the user layer, or from
	/// the floating SelectionLayer with its transform applied) onto a new
	/// surface covering the given canvas rectangle.
	/// </summary>
	private ImageSurface RenderSelectionPixels (RectangleI cover, bool copy_from_user_layer)
	{
		ImageSurface surface = CairoExtensions.CreateImageSurface (Format.Argb32, cover.Width, cover.Height);

		using (Context g = new (surface)) {
			g.Translate (-cover.X, -cover.Y);
			Selection.Clip (g);

			if (copy_from_user_layer) {
				g.SetSourceSurface (Layers.CurrentUserLayer.Surface, 0, 0);
				g.Paint ();
			} else {
				Layers.SelectionLayer.DrawWithOperator (g, Operator.Source, opacity: 1.0, transform: true);
			}
		}

		return surface;
	}

	/// <summary>
	/// Returns the selected pixels transformed to the given geometry, on a
	/// canvas-aligned surface. The document is not modified.
	/// </summary>
	public ImageSurface CreateResizedSelectionSurface (
		SelectionResizeGeometry geometry,
		Func<ImageSurface, ImageSurface> transformPixels)
	{
		ImageSurface surface;

		if (Layers.ShowSelectionLayer) {
			surface = CairoExtensions.CreateImageSurface (Format.Argb32, ImageSize.Width, ImageSize.Height);

			using (Context g = new (surface)) {
				Selection.Clip (g);
				Layers.SelectionLayer.DrawWithOperator (g, Operator.Source, opacity: 1.0, transform: true);
			}
		} else {
			surface = Layers.CurrentUserLayer.Surface.Clone ();
		}

		TransformSelectionPixels (surface, Selection, geometry.OldRect, geometry.NewRect, geometry.NewSelection, transformPixels);

		return surface;
	}

	/// <summary>
	/// Snapped pixel rectangles, transform, and output selection for a selection resize.
	/// </summary>
	public readonly record struct SelectionResizeGeometry (
		RectangleI OldRect,
		RectangleI NewRect,
		Matrix Transform,
		DocumentSelection NewSelection);

	public static SelectionResizeGeometry CreateSelectionResizeGeometry (DocumentSelection selection, RectangleD newBounds)
	{
		RectangleI oldRect = selection.GetBounds ().ToInt ();
		RectangleI newRect = new (
			(int) Math.Round (newBounds.X, MidpointRounding.AwayFromZero),
			(int) Math.Round (newBounds.Y, MidpointRounding.AwayFromZero),
			Math.Max (1, (int) Math.Round (newBounds.Width, MidpointRounding.AwayFromZero)),
			Math.Max (1, (int) Math.Round (newBounds.Height, MidpointRounding.AwayFromZero)));

		Matrix transform = CairoExtensions.CreateIdentityMatrix ();
		transform.Translate (newRect.X, newRect.Y);
		transform.Scale (
			newRect.Width / (double) oldRect.Width,
			newRect.Height / (double) oldRect.Height);
		transform.Translate (-oldRect.X, -oldRect.Y);

		return new (oldRect, newRect, transform, selection.Transform (transform));
	}

	/// <summary>
	/// Exact flips and quarter turns that can be applied to the pixels
	/// inside a selection.
	/// </summary>
	public enum SelectionTransform
	{
		FlipHorizontal,
		FlipVertical,
		RotateCW,
		RotateCCW,
		Rotate180,
	}

	/// <summary>
	/// Geometry for flipping or quarter-turning a selection about its
	/// center, with the new bounds snapped like a resize.
	/// </summary>
	public static SelectionResizeGeometry CreateSelectionTransformGeometry (
		DocumentSelection selection,
		SelectionTransform transform)
	{
		RectangleI oldRect = selection.GetBounds ().ToInt ();

		bool swaps_dimensions = transform is SelectionTransform.RotateCW or SelectionTransform.RotateCCW;
		RectangleI newRect = new (
			(int) Math.Round (oldRect.X + (oldRect.Width - (swaps_dimensions ? oldRect.Height : oldRect.Width)) / 2.0, MidpointRounding.AwayFromZero),
			(int) Math.Round (oldRect.Y + (oldRect.Height - (swaps_dimensions ? oldRect.Width : oldRect.Height)) / 2.0, MidpointRounding.AwayFromZero),
			swaps_dimensions ? oldRect.Height : oldRect.Width,
			swaps_dimensions ? oldRect.Width : oldRect.Height);

		int ox = oldRect.X, oy = oldRect.Y;
		int nx = newRect.X, ny = newRect.Y;
		int nw = newRect.Width, nh = newRect.Height;

		Matrix matrix = transform switch {
			SelectionTransform.FlipHorizontal => CairoExtensions.CreateMatrix (-1, 0, 0, 1, nx + nw + ox, 0),
			SelectionTransform.FlipVertical => CairoExtensions.CreateMatrix (1, 0, 0, -1, 0, ny + nh + oy),
			SelectionTransform.Rotate180 => CairoExtensions.CreateMatrix (-1, 0, 0, -1, nx + nw + ox, ny + nh + oy),
			SelectionTransform.RotateCW => CairoExtensions.CreateMatrix (0, -1, 1, 0, nx + nw + oy, ny - ox),
			SelectionTransform.RotateCCW => CairoExtensions.CreateMatrix (0, 1, -1, 0, nx - oy, ny + nh + ox),
			_ => throw new ArgumentOutOfRangeException (nameof (transform)),
		};

		return new (oldRect, newRect, matrix, selection.Transform (matrix));
	}

	/// <summary>
	/// Replace the selected pixels on a canvas-sized layer surface with a
	/// transformed version, using the given (snapped) geometry. The
	/// transform receives the selection's pixels cropped to its bounds
	/// and returns the replacement pixels at the new bounds' size.
	/// </summary>
	public static void TransformSelectionPixels (
		ImageSurface layer_surface,
		DocumentSelection selection,
		RectangleI oldRect,
		RectangleI newRect,
		DocumentSelection newSelection,
		Func<ImageSurface, ImageSurface> transformPixels)
	{
		DocumentSelection resized_selection = newSelection;

		// Lift the selected pixels into their own surface.
		using ImageSurface source = CairoExtensions.CreateImageSurface (
			Format.Argb32,
			oldRect.Width,
			oldRect.Height);

		using (Context g = new (source)) {
			g.Translate (-oldRect.X, -oldRect.Y);
			g.AppendPath (selection.SelectionPath);
			g.FillRule = FillRule.EvenOdd;
			g.Clip ();
			g.SetSourceSurface (layer_surface, 0, 0);
			g.Paint ();
		}

		using (Context g = new (layer_surface)) {
			g.FillRule = FillRule.EvenOdd;

			// Remove the original selection's pixels before drawing the transformed version.
			g.AppendPath (selection.SelectionPath);
			g.Operator = Operator.Clear;
			g.Fill ();
		}

		using ImageSurface transformed = transformPixels (source);

		// Replace the pixels inside the transformed selection using Source, so
		// transparent output pixels clear instead of blending underneath.
		using (Context g = new (layer_surface)) {
			g.FillRule = FillRule.EvenOdd;
			g.AppendPath (resized_selection.SelectionPath);
			g.Clip ();
			g.Operator = Operator.Source;
			g.SetSourceSurface (transformed, newRect.X, newRect.Y);
			g.Paint ();
		}
	}

	/// <summary>
	/// Exact pixel permutation for flips and 90-degree rotations. The
	/// result has the source's dimensions swapped for quarter turns.
	/// </summary>
	internal static ImageSurface PermuteSelectionPixels (ImageSurface source, SelectionTransform transform)
	{
		int width = source.Width;
		int height = source.Height;
		bool swaps_dimensions = transform is SelectionTransform.RotateCW or SelectionTransform.RotateCCW;

		ImageSurface dest = CairoExtensions.CreateImageSurface (
			Format.Argb32,
			swaps_dimensions ? height : width,
			swaps_dimensions ? width : height);

		source.Flush ();

		ReadOnlySpan<ColorBgra> src = source.GetReadOnlyPixelData ();
		Span<ColorBgra> dst = dest.GetPixelData ();

		for (int y = 0; y < dest.Height; y++) {
			for (int x = 0; x < dest.Width; x++) {
				dst[y * dest.Width + x] = transform switch {
					SelectionTransform.FlipHorizontal => src[y * width + (width - 1 - x)],
					SelectionTransform.FlipVertical => src[(height - 1 - y) * width + x],
					SelectionTransform.Rotate180 => src[(height - 1 - y) * width + (width - 1 - x)],
					SelectionTransform.RotateCW => src[(height - 1 - x) * width + y],
					SelectionTransform.RotateCCW => src[x * width + (width - 1 - y)],
					_ => throw new ArgumentOutOfRangeException (nameof (transform)),
				};
			}
		}

		dest.MarkDirty ();
		return dest;
	}

	// Rotate image 180 degrees (flip H+V)
	public void RotateImage180 ()
	{
		RotateImage (new DegreesAngle (180));
	}

	public void RotateImageCW ()
	{
		RotateImage (new DegreesAngle (90));
	}

	public void RotateImageCCW ()
	{
		RotateImage (new DegreesAngle (-90));
	}

	/// <summary>
	/// Rotates the image by the specified angle (in degrees)
	/// </summary>
	private void RotateImage (DegreesAngle angle)
	{
		Size new_size = Layer.RotateDimensions (ImageSize, angle);

		foreach (var layer in Layers.UserLayers)
			layer.Rotate (angle, ImageSize, new_size);

		ImageSize = new_size;
		Workspace.ViewSize = new_size;

		actions.View.UpdateCanvasScale ();
		ResetSelectionPaths ();
		Workspace.Invalidate ();
	}

	// Returns true if successful, false if canceled
	public Task<bool> Save (bool saveAs)
	{
		return actions.File.RaiseSaveDocument (this, saveAs);
	}

	/// <summary>
	/// Signal to the TextTool that an ImageSurface was cloned.
	/// </summary>
	public void SignalSurfaceCloned ()
	{
		LayerCloned?.Invoke ();
	}

	private void OnIsDirtyChanged ()
	{
		IsDirtyChanged?.Invoke (this, EventArgs.Empty);
	}

	private void OnRenamed ()
	{
		Renamed?.Invoke (this, EventArgs.Empty);
	}

	private void OnSelectionChanged ()
	{
		SelectionChanged?.Invoke (this, EventArgs.Empty);
	}

	public event EventHandler? IsDirtyChanged;
	public event EventHandler? Renamed;
	public event LayerCloneEvent? LayerCloned;
	public event EventHandler? SelectionChanged;
	public event EventHandler? ImageSizeChanged;
}
