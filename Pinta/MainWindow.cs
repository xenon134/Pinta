//
// MainWindow.cs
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
using System.Linq;
using Mono.Addins;
using Pinta.Core;
using Pinta.Docking;
using Pinta.Gui.Widgets;
using Pinta.Resources;
using Pinta.Tools;

namespace Pinta;

internal sealed class MainWindow
{
	readonly Adw.Application app;
	// NRT - Created in OnActivated
	WindowShell window_shell = null!;
	Dock dock = null!;
	Gio.Menu menu_bar = null!;
	Gio.Menu image_menu = null!;
	Gio.Menu view_menu = null!;

	CanvasPad canvas_pad = null!;

	private int main_thread_id = -1;
	private Gtk.DropTarget drop_target = null!;
	// The most recently used selection tool, used by the 'S' shortcut.
	private BaseTool? last_selection_tool;

	public MainWindow (Adw.Application app)
	{
		this.app = app;

		// Set the human-readable application name, used by e.g. gtk_recent_manager_add_item().
		GLib.Functions.SetApplicationName (Translations.GetString ("Pinta"));
	}

	/// <summary>
	/// Performs any initialization that is not related to showing a new
	/// window (i.e. the Activate () method).
	/// In particular, the application menu must be initialized here in order to
	/// appear in the application window later (Gtk.Application.Menubar).
	/// </summary>
	public void Startup ()
	{
		CreateMainMenu ();
	}

	public void Activate ()
	{
		// Build our window
		CreateWindow ();

		// Initialize interface things
		_ = new ActionHandlers ();

		PintaCore.Chrome.InitializeProgessDialog (ProgressDialog.New (PintaCore.Chrome));
		PintaCore.Chrome.InitializeErrorDialogHandler (ErrorDialog.ShowError);
		PintaCore.Chrome.InitializeMessageDialog (ErrorDialog.ShowMessage);
		PintaCore.Chrome.InitializeSimpleEffectDialog (SimpleEffectDialog.Launch);

		PintaCore.Initialize ();

		// Initialize extensions
		string addins_dir = System.IO.Path.Combine (PintaCore.Settings.GetUserSettingsDirectory (), "addins");
		AddinManager.Initialize (addins_dir);

		AddinManager.Registry.Update ();
		var setupService = new AddinSetupService (AddinManager.Registry);
		if (!setupService.AreRepositoriesRegistered ())
			setupService.RegisterRepositories (true);

		// Look out for any changes in extensions
		main_thread_id = Environment.CurrentManagedThreadId;
		AddinManager.AddExtensionNodeHandler (typeof (IExtension), OnExtensionChanged);

		// Load the user's previous settings
		LoadUserSettings ();
		PintaCore.Actions.App.BeforeQuit += delegate { SaveUserSettings (); };

		// We support drag and drop for URIs, which are converted into a Gdk.FileList.
		drop_target = Gtk.DropTarget.New (Gdk.FileList.GetGType (), Gdk.DragAction.Copy);
		drop_target.OnDrop += HandleDrop;
		window_shell.Window.AddController (drop_target);

		// Handle a few main window specific actions
		window_shell.Window.OnCloseRequest += HandleCloseRequest;

		// Add custom key handling during the capture phase. For example, this ensures that the "-" key
		// can be typed into the dash pattern box instead of being handled as a shortcut
		var key_controller = Gtk.EventControllerKey.New ();
		key_controller.SetPropagationPhase (Gtk.PropagationPhase.Capture);
		key_controller.OnKeyPressed += HandleGlobalKeyPress;
		key_controller.OnKeyReleased += HandleGlobalKeyRelease;
		window_shell.Window.AddController (key_controller);

		// TODO: These need to be [re]moved when we redo zoom support
		PintaCore.Actions.View.ZoomToWindow.Activated += ZoomToWindow_Activated;
		PintaCore.Actions.View.ZoomToSelection.Activated += ZoomToSelection_Activated;

		PintaCore.Workspace.ActiveDocumentChanged += ActiveDocumentChanged;

		PintaCore.Tools.ToolActivated += (_, e) => HandleToolActivated (e.Tool);
		HandleToolActivated (PintaCore.Tools.CurrentTool);

		PintaCore.Workspace.DocumentActivated += Workspace_DocumentCreated;
		PintaCore.Workspace.DocumentClosed += Workspace_DocumentClosed;

		DockNotebook notebook = canvas_pad.Notebook;
		notebook.TabClosed += DockNotebook_TabClosed;
		notebook.ActiveTabChanged += DockNotebook_ActiveTabChanged;
	}

	private void Workspace_DocumentClosed (object? sender, DocumentEventArgs e)
	{
		var tab = FindTabWithCanvas ((CanvasWindow) e.Document.Workspace.CanvasWindow);

		if (tab != null)
			canvas_pad.Notebook.RemoveTab (tab);
	}

	private void DockNotebook_TabClosed (object? sender, TabClosedEventArgs e)
	{
		var view = (DocumentViewContent) e.Item;

		int index = PintaCore.Workspace.OpenDocuments.IndexOf (view.Document);
		if (index < 0)
			return;

		PintaCore.Workspace.SetActiveDocument (index);
		PintaCore.Actions.File.Close.Activate ();

		if (PintaCore.Workspace.OpenDocuments.IndexOf (view.Document) < 0)
			return;

		// User must have canceled the close
		e.Cancel = true;
	}

	private void DockNotebook_ActiveTabChanged (object? sender, EventArgs e)
	{
		var item = canvas_pad.Notebook.ActiveItem;

		if (item == null)
			return;

		var view = (DocumentViewContent) item;

		int index = PintaCore.Workspace.OpenDocuments.IndexOf (view.Document);
		PintaCore.Workspace.SetActiveDocument (index);
		((CanvasWindow) view.Widget).Canvas.Cursor = PintaCore.Tools.CurrentTool?.CurrentCursor;
	}

	private void Workspace_DocumentCreated (object? sender, DocumentEventArgs e)
	{
		var doc = e.Document;

		var notebook = canvas_pad.Notebook;
		int selected_index = notebook.ActiveItemIndex;

		CanvasWindow canvas = CanvasWindow.New (
			PintaCore.Chrome,
			PintaCore.Tools,
			doc, PintaCore.CanvasGrid, PintaCore.Settings);
		canvas.RulersVisible = PintaCore.Actions.View.Rulers.Value;
		canvas.RulerMetric = GetCurrentRulerMetric ();
		doc.Workspace.CanvasWindow = canvas;
		doc.Workspace.Canvas = canvas.Canvas;

		DocumentViewContent my_content = new (doc, canvas);

		// Insert our tab to the right of the currently selected tab
		notebook.InsertTab (my_content, selected_index + 1);

		// Zoom to window only on first show (if we do it always, it will be called on every resize)
		// Note: this does seem to allow a small flicker where large images are shown at 100% zoom before
		// zooming out (Bug 1959673)
		// If the canvas is turned into a custom Gtk.Widget subclass in the future, this could
		// perhaps be done on the first measurement request

		bool canvasHasBeenShown = false;

		Gtk.Viewport view = (Gtk.Viewport) doc.Workspace.Canvas.Parent!;
		view.Hadjustment!.OnChanged += (o, e2) => {
			if (canvasHasBeenShown)
				return;

			GLib.Functions.IdleAdd (
				0,
				() => {
					ZoomToWindow_Activated (o, e);
					PintaCore.Workspace.Invalidate ();
					return false;
				}
			);

			canvasHasBeenShown = true;
		};

		PintaCore.Actions.View.Rulers.Toggled += (active, _) => { canvas.RulersVisible = active; };
		PintaCore.Actions.View.RulerMetric.OnActivate += (o, args) => {
			PintaCore.Actions.View.RulerMetric.ChangeState (args.Parameter!);
			canvas.RulerMetric = GetCurrentRulerMetric ();
		};
	}

	private static MetricType GetCurrentRulerMetric ()
	{
		GLib.Variant state = PintaCore.Actions.View.RulerMetric.GetState () ??
			throw new InvalidOperationException ("action should not be stateless");

		return (MetricType) state.GetInt32 ();
	}

	private bool HandleGlobalKeyPress (
		Gtk.EventControllerKey controller,
		Gtk.EventControllerKey.KeyPressedSignalArgs args)
	{
		// Give the widget that has focus a first shot at handling the event.
		// Otherwise, key presses may be intercepted by shortcuts for menu items.
		if (SendToFocusWidget (controller))
			return true;

		// Give the Canvas (and by extension the tools)
		// first shot at handling the event if
		// the mouse pointer is on the canvas
		if (PintaCore.Workspace.HasOpenDocuments) {
			var canvas_window = (CanvasWindow) PintaCore.Workspace.ActiveWorkspace.CanvasWindow;

			if ((canvas_window.HasFocus || canvas_window.IsMouseOnCanvas) &&
				 canvas_window.DoKeyPressEvent (controller, args)) {
				return true;
			}
		}

		// 'S' toggles between the last selection tool and Move Selected Pixels,
		// rather than cycling through all of the selection tools.
		if (!args.State.HasModifierKey ()
			&& args.GetKey ().ToUpper ().Value == Gdk.Constants.KEY_S
			&& ToggleSelectionAndMove ())
			return true;

		// Ctrl+R resizes the selection when one is active, otherwise it falls
		// through to the Resize Image shortcut.
		if (args.State.IsControlPressed ()
			&& !args.State.IsShiftPressed ()
			&& !args.State.IsAltPressed ()
			&& args.GetKey ().ToUpper ().Value == Gdk.Constants.KEY_R
			&& PintaCore.Workspace.HasOpenDocuments
			&& PintaCore.Workspace.ActiveDocument.Selection.Visible) {
			PintaCore.Actions.Edit.ResizeSelection.Activate ();
			return true;
		}

		// If the canvas/tool didn't consume it, see if its a toolbox shortcut
		if (!args.State.HasModifierKey () && PintaCore.Tools.SetCurrentTool (args.GetKey ()))
			return true;

		// Finally, see if the palette widget wants it.
		bool shouldSwapColors = !args.State.HasModifierKey () && args.GetKey ().ToUpper ().Value == Gdk.Constants.KEY_X;

		if (shouldSwapColors) {
			PintaCore.Palette.SwapColors ();
			return true;
		}

		// We return 'false' to indicate that nobody consumed it
		return false;
	}

	/// <summary>
	/// Handles the 'S' shortcut: toggle between the most recently used selection
	/// tool and the tool that moves the selected pixels.
	/// </summary>
	private bool ToggleSelectionAndMove ()
	{
		if (PintaCore.Tools.CurrentTool is MoveSelectedTool) {
			BaseTool? selection_tool = last_selection_tool
				?? PintaCore.Tools.OfType<RectangleSelectTool> ().FirstOrDefault ();

			if (selection_tool is null)
				return false;

			PintaCore.Tools.SetCurrentTool (selection_tool);
			return true;
		}

		BaseTool? move_tool = PintaCore.Tools.OfType<MoveSelectedTool> ().FirstOrDefault ();
		if (move_tool is null)
			return false;

		PintaCore.Tools.SetCurrentTool (move_tool);
		return true;
	}

	private void HandleToolActivated (BaseTool? tool)
	{
		if (tool is RectangleSelectTool or EllipseSelectTool or LassoSelectTool or MagicWandTool)
			last_selection_tool = tool;
	}

	private void HandleGlobalKeyRelease (
		Gtk.EventControllerKey controller,
		Gtk.EventControllerKey.KeyReleasedSignalArgs args)
	{
		if (SendToFocusWidget (controller) || !PintaCore.Workspace.HasOpenDocuments)
			return;

		// Give the Canvas (and by extension the tools)
		// first shot at handling the event if
		// the mouse pointer is on the canvas
		var canvas_window = (CanvasWindow) PintaCore.Workspace.ActiveWorkspace.CanvasWindow;

		if (canvas_window.HasFocus || canvas_window.IsMouseOnCanvas)
			canvas_window.DoKeyReleaseEvent (controller, args);
	}

	private bool SendToFocusWidget (Gtk.EventControllerKey key_controller)
	{
		var widget = window_shell.Window.FocusWidget;
		if (widget != null && key_controller.Forward (widget)) return true;
		return false;
	}

	// Called when an extension node is added or removed
	// Note this may be called from any thread, not just the main UI thread!
	private void OnExtensionChanged (object s, ExtensionNodeEventArgs args)
	{
		// Run synchronously if invoked from the main thread, e.g. when loading
		// addins at startup we require them to be immediately loaded.
		if (Environment.CurrentManagedThreadId == main_thread_id)
			UpdateExtension (args);
		else {
			// Otherwise, schedule the addin to be loaded/unloaded from the main thread
			// in case it touches the UI, e.g. to update menu items.
			GLib.Functions.IdleAdd (GLib.Constants.PRIORITY_DEFAULT_IDLE, () => {
				UpdateExtension (args);
				return false;
			});
		}
	}

	private static void UpdateExtension (ExtensionNodeEventArgs args)
	{
		if (args.Change == ExtensionChange.Add) {
			try {
				IExtension extension = (IExtension) args.ExtensionObject;
				extension.Initialize ();
			} catch (Exception e) {
				// Translators: {0} is the name of an add-in.
				string body = Translations.GetString ("The '{0}' add-in may not be compatible with this version of Pinta", args.ExtensionNode.Addin.Id);
				_ = PintaCore.Chrome.ShowErrorDialog (
					PintaCore.Chrome.MainWindow,
					Translations.GetString ("Failed to initialize add-in"),
					body, e.ToString ());
			}
		} else {
			IExtension extension = (IExtension) args.ExtensionObject;
			extension.Uninitialize ();
		}
	}

	private void CreateWindow ()
	{
		// Check for stored window settings
		int width = PintaCore.Settings.GetSetting (SettingNames.WINDOW_SIZE_WIDTH, 1100);
		int height = PintaCore.Settings.GetSetting (SettingNames.WINDOW_SIZE_HEIGHT, 750);
		bool maximize = PintaCore.Settings.GetSetting (SettingNames.WINDOW_MAXIMIZED, false);

		ResourceLoader.LoadCssStyles ();

		window_shell = new WindowShell (
			app,
			"Pinta.GenericWindow",
			"Pinta",
			width,
			height,
			useMenuBar: IsUsingMenuBar (),
			maximize);

		CreateMainToolBar ();
		CreateRibbon ();

		CreatePanels ();
		CreateStatusBar ();

		app.AddWindow (window_shell.Window);

		PintaCore.Chrome.InitializeApplication (app);
		PintaCore.Chrome.InitializeWindowShell (window_shell.Window);
	}

	private bool IsUsingMenuBar ()
	{
		return PintaCore.Settings.GetSetting (SettingNames.MENUBAR_SHOWN, SettingDefaults.MenuBarShown ());
	}

	private void CreateMainMenu ()
	{
		bool usingMenuBar = IsUsingMenuBar ();
		bool isMac = PintaCore.System.OperatingSystem == OS.Mac;

		// When using a header bar, the View, Image, Effects, and Adjustments menus
		// are shown as menu buttons in the toolbar (see CreateMainToolBar ())

		Gio.Menu fileMenu = Gio.Menu.New ();
		Gio.Menu editMenu = Gio.Menu.New ();
		Gio.Menu imageMenu = Gio.Menu.New ();
		Gio.Menu adjustmentsMenu = Gio.Menu.New ();
		Gio.Menu effectsMenu = Gio.Menu.New ();
		Gio.Menu addinsMenu = Gio.Menu.New ();
		Gio.Menu windowMenu = Gio.Menu.New ();
		Gio.Menu helpMenu = Gio.Menu.New ();
		Gio.Menu padSection = Gio.Menu.New ();

		Gio.Menu viewMenu = Gio.Menu.New ();
		viewMenu.AppendSection (null, padSection);

		Gio.Menu menuBar = Gio.Menu.New ();
		menuBar.AppendSubmenu (Translations.GetString ("_File"), fileMenu);
		menuBar.AppendSubmenu (Translations.GetString ("_Edit"), editMenu);
		if (usingMenuBar) {
			menuBar.AppendSubmenu (Translations.GetString ("_View"), viewMenu);
			menuBar.AppendSubmenu (Translations.GetString ("_Image"), imageMenu);
			menuBar.AppendSubmenu (Translations.GetString ("_Adjustments"), adjustmentsMenu);
			menuBar.AppendSubmenu (Translations.GetString ("Effe_cts"), effectsMenu);
		}
		menuBar.AppendSubmenu (Translations.GetString ("A_dd-ins"), addinsMenu);
		menuBar.AppendSubmenu (Translations.GetString ("_Window"), windowMenu);
		menuBar.AppendSubmenu (Translations.GetString ("_Help"), helpMenu);

		// --- Global initializations

		if (usingMenuBar)
			app.Menubar = menuBar;

		// Since GTK 4.14 there is an autogenerated Application menu, so we just need
		// to register actions with matching names for About, Quit, etc
		// https://gitlab.gnome.org/GNOME/gtk/-/issues/6762
		// For non-macOS, we still register the commands here and then other menus add the items.
		PintaCore.Actions.App.RegisterActions (app);

		PintaCore.Actions.File.RegisterActions (app, fileMenu);
		PintaCore.Actions.Edit.RegisterActions (app, editMenu);
		PintaCore.Actions.View.RegisterActions (app, viewMenu);
		PintaCore.Actions.Image.RegisterActions (app, imageMenu);
		PintaCore.Actions.Layers.RegisterActions (app);
		PintaCore.Actions.Addins.RegisterActions (app, addinsMenu);
		PintaCore.Actions.Window.RegisterActions (app, windowMenu);
		PintaCore.Actions.Help.RegisterActions (app, helpMenu);

		// When using a header bar, show preferences in the main menu.
		// Otherwise, add it to the Edit menu (except for macOS, which shows this in the App menu).
		if (!usingMenuBar || !isMac) {
			Gio.Menu prefsSection = Gio.Menu.New ();
			prefsSection.AppendItem (PintaCore.Actions.App.Preferences.CreateMenuItem ());

			if (!usingMenuBar) {
				menuBar.AppendSection (null, prefsSection);
			} else {
				editMenu.AppendSection (null, prefsSection);
			}
		}

		PintaCore.Chrome.InitializeMainMenu (adjustmentsMenu, effectsMenu);

		// --- References to keep

		image_menu = imageMenu;
		menu_bar = menuBar;
		view_menu = viewMenu;
	}

	private void CreateMainToolBar ()
	{
		if (window_shell.HeaderBar is not null) {
			var headerBar = window_shell.HeaderBar;
			headerBar.PackEnd (GtkExtensions.CreateMenuButton (
				this.menu_bar,
				Resources.StandardIcons.OpenMenu,
				Translations.GetString ("Main Menu")));

			headerBar.PackEnd (GtkExtensions.CreateMenuButton (
				PintaCore.Chrome.EffectsMenu,
				Resources.Icons.EffectsDefault,
				Translations.GetString ("Effects")));

			headerBar.PackEnd (GtkExtensions.CreateMenuButton (
				PintaCore.Chrome.AdjustmentsMenu,
				Resources.Icons.AdjustmentsDefault,
				Translations.GetString ("Adjustments")));

			headerBar.PackEnd (GtkExtensions.CreateMenuButton (
				this.image_menu,
				Resources.StandardIcons.ImageGeneric,
				Translations.GetString ("Image")));

			headerBar.PackEnd (GtkExtensions.CreateMenuButton (
				this.view_menu,
				Resources.StandardIcons.ViewReveal,
				Translations.GetString ("View")));

			PintaCore.Actions.CreateHeaderToolBar (headerBar);
		} else {
			var main_toolbar = window_shell.CreateToolBar ("main_toolbar");
			PintaCore.Actions.CreateToolBar (main_toolbar);
		}
	}

	private void CreateRibbon ()
	{
		Gtk.Box ribbon = window_shell.CreateToolBar ("ribbon");
		ribbon.HeightRequest = 108;

		// --- Selection: a single large button for the active selection tool.
		// Its dropdown holds the other selection tools and the common commands,
		// like Paint's combined Selection button.
		Gtk.ToggleButton selection_button = RibbonControls.CreateBigToggle (Translations.GetString ("Selection tools"));
		selection_button.IconName = Resources.Icons.ToolSelectRectangle;

		Gtk.Popover selection_popover = Gtk.Popover.New ();
		Gtk.Box selection_menu = RibbonControls.CreateMenu ();
		selection_popover.Child = selection_menu;
		selection_popover.OnShow += (_, _) => PopulateSelectionMenu (selection_menu, selection_popover);

		Gtk.Box selection_content = RibbonBar.CreateContent ();
		selection_content.Append (RibbonControls.AddChevron (selection_button, selection_popover, Translations.GetString ("Selection options")));

		// --- Image: crop, rotate and mirror dropdowns, plus a placeholder for
		// the (not yet implemented) remove background action.
		// The rotate/mirror entries act on the selection when one is active,
		// and on the whole image otherwise.
		void AppendTransformEntry (Gtk.Box menu, Gtk.Popover popover, Command image_command, Command selection_command)
		{
			RibbonControls.AppendLabeledEntry (menu, image_command.Label, () => {
				popover.Popdown ();

				bool selection_active = PintaCore.Workspace.HasOpenDocuments
					&& PintaCore.Workspace.ActiveDocument.Selection.Visible;

				(selection_active ? selection_command : image_command).Activate ();
			});
		}

		Gtk.Box image_content = RibbonBar.CreateContent ();
		Gtk.Grid image_grid = Gtk.Grid.New ();
		image_grid.ColumnSpacing = 6;
		image_grid.RowSpacing = 6;
		image_grid.Attach (PintaCore.Actions.Image.CropToSelection.CreateToolBarItem (), 0, 0, 1, 1);

		Gtk.Popover rotate_popover = Gtk.Popover.New ();
		Gtk.Box rotate_menu = RibbonControls.CreateMenu ();
		AppendTransformEntry (rotate_menu, rotate_popover, PintaCore.Actions.Image.RotateCW, PintaCore.Actions.Edit.RotateSelectionCW);
		AppendTransformEntry (rotate_menu, rotate_popover, PintaCore.Actions.Image.RotateCCW, PintaCore.Actions.Edit.RotateSelectionCCW);
		AppendTransformEntry (rotate_menu, rotate_popover, PintaCore.Actions.Image.Rotate180, PintaCore.Actions.Edit.RotateSelection180);
		rotate_popover.Child = rotate_menu;
		image_grid.Attach (RibbonControls.CreateMenuButton (Resources.Icons.ImageRotate90CW, Translations.GetString ("Rotate"), rotate_popover), 1, 0, 1, 1);

		Gtk.Popover mirror_popover = Gtk.Popover.New ();
		Gtk.Box mirror_menu = RibbonControls.CreateMenu ();
		AppendTransformEntry (mirror_menu, mirror_popover, PintaCore.Actions.Image.FlipHorizontal, PintaCore.Actions.Edit.FlipSelectionHorizontal);
		AppendTransformEntry (mirror_menu, mirror_popover, PintaCore.Actions.Image.FlipVertical, PintaCore.Actions.Edit.FlipSelectionVertical);
		mirror_popover.Child = mirror_menu;
		image_grid.Attach (RibbonControls.CreateMenuButton (Resources.Icons.ImageFlipHorizontal, Translations.GetString ("Mirror"), mirror_popover), 0, 1, 1, 1);

		Gtk.Button remove_background = Gtk.Button.New ();
		remove_background.IconName = "edit-clear-symbolic";
		remove_background.TooltipText = Translations.GetString ("Remove background (not available yet)");
		remove_background.Sensitive = false;
		remove_background.SetCssClasses ([AdwaitaStyles.Flat]);
		image_grid.Attach (remove_background, 1, 1, 1, 1);

		image_content.Append (image_grid);

		// --- Tools: the everyday tools Paint shows in its Tools group.
		ToolBoxWidget tools_box = ToolBoxWidget.New (
			PintaCore.Tools,
			filter: IsToolsGroupTool,
			order: ToolsGroupOrder);

		Gtk.Box tools_content = RibbonBar.CreateContent ();
		tools_content.Append (tools_box);

		// --- Brushes: the paintbrush plus a dropdown of its brush types.
		Gtk.ToggleButton brushes_button = RibbonControls.CreateBigToggle (Translations.GetString ("Paintbrush"));
		brushes_button.IconName = Resources.Icons.ToolPaintBrush;

		Gtk.Popover brushes_popover = Gtk.Popover.New ();
		Gtk.Box brushes_menu = RibbonControls.CreateMenu ();
		brushes_popover.Child = brushes_menu;
		brushes_popover.OnShow += (_, _) => PopulateBrushesMenu (brushes_menu, brushes_popover);

		Gtk.Box brushes_content = RibbonBar.CreateContent ();
		brushes_content.Append (RibbonControls.AddChevron (brushes_button, brushes_popover, Translations.GetString ("Brush types")));

		// --- Shapes: all remaining drawing tools live in one dropdown.
		Gtk.Popover shapes_popover = Gtk.Popover.New ();
		Gtk.Box shapes_menu = RibbonControls.CreateMenu ();
		shapes_popover.Child = shapes_menu;
		shapes_popover.OnShow += (_, _) => PopulateShapesMenu (shapes_menu, shapes_popover);

		Gtk.Box shapes_content = RibbonBar.CreateContent ();
		shapes_content.Append (RibbonControls.CreateBigMenuButton (Resources.Icons.ToolRectangle, Translations.GetString ("Shapes"), shapes_popover));

		// --- Colors: Pinta's palette strip, given its natural width so that no
		// swatches are clipped.
		StatusBarColorPaletteWidget palette = StatusBarColorPaletteWidget.New (PintaCore.Chrome, PintaCore.Palette, PintaCore.System);
		palette.Hexpand = false;
		palette.WidthRequest = palette.PreferredWidth + 2;

		Gtk.Box colors_content = RibbonBar.CreateContent ();
		colors_content.Append (palette);

		// --- Layers: shows/hides the right-hand pads.
		Gtk.ToggleButton layers_button = Gtk.ToggleButton.New ();
		layers_button.IconName = Resources.Icons.LayerDuplicate;
		layers_button.TooltipText = Translations.GetString ("Layers");
		layers_button.Active = PintaCore.Actions.View.ToolWindows.Value;
		layers_button.OnToggled += (_, _) => PintaCore.Actions.View.ToolWindows.Value = layers_button.Active;
		PintaCore.Actions.View.ToolWindows.Toggled += (value, _) => layers_button.Active = value;

		Gtk.Box layers_content = RibbonBar.CreateContent ();
		layers_content.Append (layers_button);

		// --- Tool options: contextual controls for the active tool. They follow
		// the ribbon groups directly so that there is no empty stretch between
		// the Layers group and the options.
		Gtk.Box tool_options = RibbonBar.CreateContent ();
		tool_options.MarginStart = 6;
		tool_options.MarginEnd = 6;
		// Take the ribbon's leftover width so that the option widgets are not
		// clipped while there is still unused space to the right. They stay
		// anchored after the groups, since this is the last ribbon child.
		tool_options.Hexpand = true;
		PintaCore.Chrome.InitializeToolToolBar (tool_options);

		Gtk.Widget selection_group = RibbonBar.CreateGroup (Translations.GetString ("Selection"), selection_content);
		Gtk.Widget image_group = RibbonBar.CreateGroup (Translations.GetString ("Image"), image_content);
		Gtk.Widget tools_group = RibbonBar.CreateGroup (Translations.GetString ("Tools"), tools_content);
		Gtk.Widget brushes_group = RibbonBar.CreateGroup (Translations.GetString ("Brushes"), brushes_content);
		Gtk.Widget shapes_group = RibbonBar.CreateGroup (Translations.GetString ("Shapes"), shapes_content);
		Gtk.Widget colors_group = RibbonBar.CreateGroup (Translations.GetString ("Colors"), colors_content);
		Gtk.Widget layers_group = RibbonBar.CreateGroup (Translations.GetString ("Layers"), layers_content);

		// The groups are laid out directly in the ribbon so that they always
		// extend to their natural width instead of being clipped by a scroller.
		Gtk.Box groups = Gtk.Box.New (Gtk.Orientation.Horizontal, 0);
		groups.Valign = Gtk.Align.Center;
		groups.Hexpand = true;

		groups.Append (selection_group);
		groups.Append (RibbonBar.CreateSeparator ());
		groups.Append (image_group);
		groups.Append (RibbonBar.CreateSeparator ());
		groups.Append (tools_group);
		groups.Append (RibbonBar.CreateSeparator ());
		groups.Append (brushes_group);
		groups.Append (RibbonBar.CreateSeparator ());
		groups.Append (shapes_group);
		groups.Append (RibbonBar.CreateSeparator ());
		groups.Append (colors_group);
		groups.Append (RibbonBar.CreateSeparator ());
		groups.Append (layers_group);

		// The groups live in a horizontal scroller so that every control stays
		// reachable when the window is narrower than the full ribbon. The
		// scroller keeps its natural width rather than expanding, so the tool
		// options sit directly after the Layers group instead of across a large
		// empty stretch.
		Gtk.ScrolledWindow group_scroller = Gtk.ScrolledWindow.New ();
		group_scroller.Hexpand = false;
		group_scroller.Vexpand = false;
		group_scroller.HscrollbarPolicy = Gtk.PolicyType.Automatic;
		group_scroller.VscrollbarPolicy = Gtk.PolicyType.Never;
		group_scroller.PropagateNaturalWidth = true;
		group_scroller.PropagateNaturalHeight = true;
		group_scroller.Child = groups;
		group_scroller.AddCssClass ("ribbon-scroller");

		ribbon.Append (group_scroller);
		ribbon.Append (RibbonBar.CreateSeparator ());
		ribbon.Append (tool_options);

		// The View > Toolbox toggle now hides the ribbon's tool group rather than
		// the (removed) vertical tool palette.
		PintaCore.Chrome.InitializeToolBox (tools_group);

		// Keep the big Selection/Brushes buttons in sync with the active tool.
		_ = new RibbonControls.PrimaryButtonSync (
			PintaCore.Tools,
			selection_button,
			brushes_button,
			IsToolsGroupTool);
	}

	/// <summary>
	/// Fills the Selection dropdown. The tools are registered after the window
	/// is created, so the menu is built the first time it is opened.
	/// </summary>
	private static void PopulateSelectionMenu (Gtk.Box menu, Gtk.Popover popover)
	{
		if (menu.GetFirstChild () is not null)
			return;

		foreach (BaseTool tool in new BaseTool?[] {
			FindTool<RectangleSelectTool> (),
			FindTool<EllipseSelectTool> (),
			FindTool<LassoSelectTool> (),
			FindTool<MagicWandTool> (),
		}.OfType<BaseTool> ())
			RibbonControls.AppendToolEntry (menu, PintaCore.Tools, tool, popover);

		RibbonControls.AppendSeparator (menu);

		foreach (BaseTool tool in new BaseTool?[] {
			FindTool<MoveSelectionTool> (),
			FindTool<MoveSelectedTool> (),
		}.OfType<BaseTool> ())
			RibbonControls.AppendToolEntry (menu, PintaCore.Tools, tool, popover);

		RibbonControls.AppendSeparator (menu);
		RibbonControls.AppendCommandEntry (menu, PintaCore.Actions.Edit.SelectAll, popover);
		RibbonControls.AppendCommandEntry (menu, PintaCore.Actions.Edit.Deselect, popover);
		RibbonControls.AppendCommandEntry (menu, PintaCore.Actions.Edit.InvertSelection, popover);
	}

	/// <summary>
	/// Fills the Brushes dropdown with the available brush types.
	/// </summary>
	private static void PopulateBrushesMenu (Gtk.Box menu, Gtk.Popover popover)
	{
		if (menu.GetFirstChild () is not null)
			return;

		PaintBrushTool? brush_tool = FindTool<PaintBrushTool> ();
		if (brush_tool is null)
			return;

		foreach (string brush_name in brush_tool.BrushNames) {
			string name = brush_name;
			RibbonControls.AppendLabeledEntry (menu, name, () => {
				popover.Popdown ();
				PintaCore.Tools.SetCurrentTool (brush_tool);
				brush_tool.SelectBrush (name);
			});
		}
	}

	/// <summary>
	/// Fills the Shapes dropdown with all remaining drawing tools.
	/// </summary>
	private static void PopulateShapesMenu (Gtk.Box menu, Gtk.Popover popover)
	{
		if (menu.GetFirstChild () is not null)
			return;

		foreach (BaseTool tool in new BaseTool?[] {
			FindTool<GradientTool> (),
			FindTool<LineCurveTool> (),
			FindTool<RectangleTool> (),
			FindTool<RoundedRectangleTool> (),
			FindTool<EllipseTool> (),
			FindTool<FreeformShapeTool> (),
			FindTool<CloneStampTool> (),
			FindTool<RecolorTool> (),
		}.OfType<BaseTool> ())
			RibbonControls.AppendToolEntry (menu, PintaCore.Tools, tool, popover);
	}

	/// <summary>
	/// Looks up the instance of a tool that Pinta registered at startup.
	/// </summary>
	private static T? FindTool<T> () where T : BaseTool
		=> PintaCore.Tools.OfType<T> ().FirstOrDefault ();

	/// <summary>
	/// The tools that Paint surfaces directly in its Tools group.
	/// </summary>
	private static bool IsToolsGroupTool (BaseTool tool)
		=> tool is PencilTool
			or PaintBucketTool
			or TextTool
			or EraserTool
			or ColorPickerTool;

	/// <summary>
	/// Left-to-right order of the Tools group, matching Paint's layout.
	/// </summary>
	private static int ToolsGroupOrder (BaseTool tool)
		=> tool switch {
			PencilTool => 0,
			PaintBucketTool => 1,
			TextTool => 2,
			EraserTool => 3,
			ColorPickerTool => 4,
			_ => 5,
		};

	private void CreateStatusBar ()
	{
		Gtk.Box statusbar = window_shell.CreateStatusBar ("statusbar");

		PintaCore.Actions.CreateStatusBar (statusbar, PintaCore.Workspace);

		PintaCore.Chrome.InitializeStatusBar (statusbar);
	}

	private void CreatePanels ()
	{
		Gtk.Box panel_container = window_shell.CreateWorkspace ();
		CreateDockAndPads (panel_container);
	}

	private void CreateDockAndPads (Gtk.Box container)
	{
		// The tool palette now lives in the ribbon (see CreateRibbon), so the
		// workspace only holds the canvas and the docked pads.
		dock = Dock.New ();
		dock.Hexpand = true;
		dock.Halign = Gtk.Align.Fill;
		PintaCore.Chrome.InitializeDock (dock);

		// Canvas pad
		canvas_pad = new CanvasPad ();
		canvas_pad.Initialize (dock);
		PintaCore.Chrome.InitializeImageTabsNotebook (canvas_pad.Notebook);

		// Layer pad
		LayersPad layers_pad = new (PintaCore.Actions.Layers);
		layers_pad.Initialize (dock);

		// History pad
		HistoryPad history_pad = new (PintaCore.Actions.Edit);
		history_pad.Initialize (dock);

		container.Append (dock);
	}

	private void LoadUserSettings ()
	{
		dock.LoadSettings (PintaCore.Settings);

		// Set selected tool to last selected or default to the PaintBrush
		PintaCore.Tools.SetCurrentTool (PintaCore.Settings.GetSetting (SettingNames.LAST_SELECTED_TOOL, "PaintBrushTool"));

		PintaCore.Actions.View.Rulers.Value = PintaCore.Settings.GetSetting (SettingNames.RULER_SHOWN, false);
		PintaCore.Actions.View.ToolBar.Value = PintaCore.Settings.GetSetting (SettingNames.TOOLBAR_SHOWN, true);
		PintaCore.Actions.View.StatusBar.Value = PintaCore.Settings.GetSetting (SettingNames.STATUSBAR_SHOWN, true);
		PintaCore.Actions.View.ToolBox.Value = PintaCore.Settings.GetSetting (SettingNames.TOOLBOX_SHOWN, true);
		PintaCore.Actions.View.ImageTabs.Value = PintaCore.Settings.GetSetting (SettingNames.IMAGE_TABS_SHOWN, true);
		PintaCore.Actions.View.ToolWindows.Value = PintaCore.Settings.GetSetting (SettingNames.TOOL_WINDOWS_SHOWN, true);

		string dialog_uri = PintaCore.Settings.GetSetting (SettingNames.LAST_DIALOG_DIRECTORY, PintaCore.RecentFiles.DefaultDialogDirectory?.GetUri () ?? "");
		PintaCore.RecentFiles.LastDialogDirectory = Gio.FileHelper.NewForUri (dialog_uri);

		MetricType ruler_metric = (MetricType) PintaCore.Settings.GetSetting (SettingNames.RULER_METRIC, (int) MetricType.Pixels);
		PintaCore.Actions.View.RulerMetric.Activate (GLib.Variant.NewInt32 ((int) ruler_metric));
	}

	private void SaveUserSettings ()
	{
		dock.SaveSettings (PintaCore.Settings);

		// Don't store the maximized height if the window is maximized
		if (!window_shell.Window.IsMaximized ()) {
			PintaCore.Settings.PutSetting (SettingNames.WINDOW_SIZE_WIDTH, window_shell.Window.GetWidth ());
			PintaCore.Settings.PutSetting (SettingNames.WINDOW_SIZE_HEIGHT, window_shell.Window.GetHeight ());
		}

		PintaCore.Settings.PutSetting (SettingNames.RULER_METRIC, (int) GetCurrentRulerMetric ());
		PintaCore.Settings.PutSetting (SettingNames.WINDOW_MAXIMIZED, window_shell.Window.IsMaximized ());
		PintaCore.Settings.PutSetting (SettingNames.RULER_SHOWN, PintaCore.Actions.View.Rulers.Value);
		PintaCore.Settings.PutSetting (SettingNames.IMAGE_TABS_SHOWN, PintaCore.Actions.View.ImageTabs.Value);
		PintaCore.Settings.PutSetting (SettingNames.TOOL_WINDOWS_SHOWN, PintaCore.Actions.View.ToolWindows.Value);
		PintaCore.Settings.PutSetting (SettingNames.TOOLBAR_SHOWN, PintaCore.Actions.View.ToolBar.Value);
		PintaCore.Settings.PutSetting (SettingNames.STATUSBAR_SHOWN, PintaCore.Actions.View.StatusBar.Value);
		PintaCore.Settings.PutSetting (SettingNames.TOOLBOX_SHOWN, PintaCore.Actions.View.ToolBox.Value);
		PintaCore.Settings.PutSetting (SettingNames.LAST_DIALOG_DIRECTORY, PintaCore.RecentFiles.LastDialogDirectory?.GetUri () ?? "");

		if (PintaCore.Tools.CurrentTool is BaseTool tool)
			PintaCore.Settings.PutSetting (SettingNames.LAST_SELECTED_TOOL, tool.GetType ().Name);

		PintaCore.Settings.DoSaveSettingsBeforeQuit ();
	}

	#region Action Handlers
	private bool HandleCloseRequest (object o, EventArgs args)
	{
		PintaCore.Actions.App.Exit.Activate ();

		// Stop the default handler from running so the user can cancel quitting.
		return true;
	}

	private bool HandleDrop (Gtk.DropTarget sender, Gtk.DropTarget.DropSignalArgs args)
	{
		if (args.Value.GetBoxed (Gdk.FileList.GetGType ()) is not Gdk.FileList file_list)
			return false;

		foreach (Gio.File file_dropped in file_list.GetFilesHelper ()) {
			Gio.File file = file_dropped;

			// On macOS, GTK4 pasteboard currently provides malformed URIs where the scheme is URL-encoded
			// (e.g., "file%3A///" instead of "file:///"). Because of this, GIO fails to recognize it as a local file.
			// This was fixed in GTK 4.23.1, so this workaround can be removed once Pinta requires GTK >= 4.23.1.
			string parseName = file_dropped.GetParseName ();
			if (parseName.StartsWith ("file%3A///", StringComparison.OrdinalIgnoreCase)) {
				string decodedUri = Uri.UnescapeDataString (parseName);
				file = Gio.FileHelper.NewForUri (decodedUri);
			}

			PintaCore.Workspace.OpenFile (file);

			if (file.GetUriScheme () is string scheme &&
			   (scheme.StartsWith ("http") || scheme.StartsWith ("ftp"))) {
				// If the file was likely dragged from a browser, mark as not having a file
				// so that the user must choose a new file to save to instead of hitting a permission error.
				PintaCore.Workspace.ActiveDocument.ClearFileReference ();
			}
		}

		return true;
	}

	private void ZoomToSelection_Activated (object sender, EventArgs e)
	{
		PintaCore.Workspace.ActiveWorkspace.ZoomToCanvasRectangle (PintaCore.Workspace.ActiveDocument.Selection.GetBounds ());
	}

	private void ZoomToWindow_Activated (object sender, EventArgs e)
	{
		int image_x = PintaCore.Workspace.ImageSize.Width;
		int image_y = PintaCore.Workspace.ImageSize.Height;

		var canvas_viewport = PintaCore.Workspace.ActiveWorkspace.Canvas.Parent!;

		int window_x = canvas_viewport.GetAllocatedWidth ();
		int window_y = canvas_viewport.GetAllocatedHeight ();

		// The scrollable area is the image plus the transparent margin drawn
		// around it (CanvasResizeHandles), so "fits" and the fit ratio must
		// leave room for that margin too, or fit-to-window would still show
		// scrollbars.
		int margin = CanvasWindow.CanvasMargin;
		int padding = 2 * margin;

		if (image_x + padding <= window_x && image_y + padding <= window_y) {
			// The image is small enough to fit in the window
			PintaCore.Actions.View.ActualSize.Activate ();
		} else {
			double ratio =
				(image_x / (double) window_x >= image_y / (double) window_y)
				? (window_x - padding - 4) / (double) image_x
				: (window_y - padding - 4) / (double) image_y;

			// The image is more constrained by width than height

			PintaCore.Workspace.Scale = ratio;
			PintaCore.Actions.View.SuspendZoomUpdate ();
			PintaCore.Actions.View.ZoomComboBox.ComboBox.GetEntry ().SetText (ViewActions.ToPercent (PintaCore.Workspace.Scale));
			PintaCore.Actions.View.ResumeZoomUpdate ();
		}

		PintaCore.Actions.View.ZoomToWindowActivated = true;
	}
	#endregion


	private void ActiveDocumentChanged (object? sender, EventArgs e)
	{
		if (!PintaCore.Workspace.HasOpenDocuments)
			return;

		PintaCore.Actions.View.SuspendZoomUpdate ();
		PintaCore.Actions.View.ZoomComboBox.ComboBox.GetEntry ().SetText (ViewActions.ToPercent (PintaCore.Workspace.Scale));
		PintaCore.Actions.View.ResumeZoomUpdate ();

		var doc = PintaCore.Workspace.ActiveDocument;
		var tab = FindTabWithCanvas ((CanvasWindow) doc.Workspace.CanvasWindow);

		if (tab != null)
			canvas_pad.Notebook.ActiveItem = tab;

		doc.Workspace.GrabFocusToCanvas ();
	}

	private IDockNotebookItem? FindTabWithCanvas (CanvasWindow canvas_window) =>
		canvas_pad.Notebook.Items
		.Where (i => ((CanvasWindow) i.Widget) == canvas_window)
		.FirstOrDefault ();
}
