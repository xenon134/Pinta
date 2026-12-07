//
// ResizeImageDialog.cs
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
using System.Diagnostics.CodeAnalysis;
using Pinta.Core;

namespace Pinta;

[GObject.Subclass<Gtk.Dialog>]
public sealed partial class ResizeImageDialog
{
	private Gtk.SpinButton horizontal_spinner;
	private Gtk.SpinButton vertical_spinner;
	private Gtk.Label horizontal_units;
	private Gtk.Label vertical_units;
	private Gtk.CheckButton aspect_checkbox;
	private Gtk.CheckButton percentage_radio;
	private Gtk.CheckButton absolute_radio;
	private Gtk.CheckButton[] resampling_radios;

	private IWorkspaceService workspace = null!; // NRT - set by factory method
	private ISettingsService settings = null!;

	private bool value_changing;
	private bool use_percentage;

	const int SPACING = 6;

	[MemberNotNull (nameof (horizontal_spinner), nameof (vertical_spinner))]
	[MemberNotNull (nameof (horizontal_units), nameof (vertical_units))]
	[MemberNotNull (nameof (aspect_checkbox), nameof (absolute_radio), nameof (percentage_radio), nameof (resampling_radios))]
	partial void Initialize ()
	{
		Gtk.SpinButton horizontalSpinner = Gtk.SpinButton.NewWithRange (1, int.MaxValue, 1);
		horizontalSpinner.OnValueChanged += horizontalSpinner_ValueChanged;
		horizontalSpinner.SetActivatesDefaultImmediate (true);

		Gtk.SpinButton verticalSpinner = Gtk.SpinButton.NewWithRange (1, int.MaxValue, 1);
		verticalSpinner.OnValueChanged += verticalSpinner_ValueChanged;
		verticalSpinner.SetActivatesDefaultImmediate (true);

		Gtk.Label horizontalUnits = CreateUnitsLabel ();
		Gtk.Label verticalUnits = CreateUnitsLabel ();

		Gtk.CheckButton aspectCheckbox = Gtk.CheckButton.NewWithLabel (Translations.GetString ("Maintain aspect ratio"));

		Gtk.Button resetButton = Gtk.Button.NewFromIconName (Resources.StandardIcons.EditUndo);
		resetButton.WidthRequest = 24;
		resetButton.HeightRequest = 24;
		resetButton.TooltipText = Translations.GetString ("Reset to image size");
		resetButton.Valign = Gtk.Align.Center;
		resetButton.OnClicked += OnResetButtonClicked;

		Gtk.CheckButton percentageRadio = Gtk.CheckButton.NewWithLabel (Translations.GetString ("Percentage"));
		percentageRadio.OnToggled += OnUnitsChanged;

		Gtk.CheckButton absoluteRadio = Gtk.CheckButton.NewWithLabel (Translations.GetString ("Pixels"));
		absoluteRadio.SetGroup (percentageRadio);
		absoluteRadio.OnToggled += OnUnitsChanged;

		Gtk.CheckButton bicubicRadio = Gtk.CheckButton.NewWithLabel (resampling_modes[0].GetLabel ());
		Gtk.CheckButton nearestRadio = Gtk.CheckButton.NewWithLabel (resampling_modes[1].GetLabel ());
		nearestRadio.SetGroup (bicubicRadio);
		bicubicRadio.Active = true;

		Gtk.Label byLabel = Gtk.Label.New (Translations.GetString ("By:"));
		byLabel.Halign = Gtk.Align.Start;

		Gtk.Label horizontalLabel = Gtk.Label.New (Translations.GetString ("Horizontal:"));
		horizontalLabel.Halign = Gtk.Align.Start;

		Gtk.Label verticalLabel = Gtk.Label.New (Translations.GetString ("Vertical:"));
		verticalLabel.Halign = Gtk.Align.Start;

		Gtk.Label resamplingLabel = Gtk.Label.New (Translations.GetString ("Resampling:"));
		resamplingLabel.Halign = Gtk.Align.Start;

		Gtk.Grid grid = Gtk.Grid.New ();
		grid.RowSpacing = SPACING;
		grid.ColumnSpacing = SPACING;
		grid.ColumnHomogeneous = false;
		grid.Attach (byLabel, 0, 0, 1, 1);
		grid.Attach (percentageRadio, 1, 0, 1, 1);
		grid.Attach (absoluteRadio, 2, 0, 1, 1);
		grid.Attach (Gtk.Image.NewFromIconName (Resources.Icons.ImageResizeWidth), 0, 1, 1, 1);
		grid.Attach (horizontalLabel, 1, 1, 1, 1);
		grid.Attach (horizontalSpinner, 2, 1, 1, 1);
		grid.Attach (horizontalUnits, 3, 1, 1, 1);
		grid.Attach (resetButton, 4, 1, 1, 2);
		grid.Attach (Gtk.Image.NewFromIconName (Resources.Icons.ImageResizeHeight), 0, 2, 1, 1);
		grid.Attach (verticalLabel, 1, 2, 1, 1);
		grid.Attach (verticalSpinner, 2, 2, 1, 1);
		grid.Attach (verticalUnits, 3, 2, 1, 1);
		grid.Attach (aspectCheckbox, 0, 3, 4, 1);
		grid.Attach (resamplingLabel, 0, 4, 1, 1);
		grid.Attach (bicubicRadio, 1, 4, 1, 1);
		grid.Attach (nearestRadio, 2, 4, 2, 1);

		// --- Initialization (Gtk.Window)

		Title = Translations.GetString ("Resize Image");
		Modal = true;

		IconName = Resources.Icons.ImageResize;

		DefaultWidth = 380;
		DefaultHeight = 240;

		// --- Initialization (Gtk.Dialog)

		this.AddCancelOkButtons ();
		this.SetDefaultResponse (Gtk.ResponseType.Ok);
		OnResponse += OnDialogResponse;

		// --- Initialization

		Gtk.Box contentArea = this.GetContentAreaBox ();
		contentArea.SetAllMargins (12);
		contentArea.Append (grid);

		// --- References to keep

		horizontal_spinner = horizontalSpinner;
		vertical_spinner = verticalSpinner;
		horizontal_units = horizontalUnits;
		vertical_units = verticalUnits;
		aspect_checkbox = aspectCheckbox;
		absolute_radio = absoluteRadio;
		percentage_radio = percentageRadio;
		resampling_radios = [bicubicRadio, nearestRadio];
	}

	private void Configure (IChromeService chrome, IWorkspaceService workspace, ISettingsService settings)
	{
		TransientFor = chrome.MainWindow;
		this.workspace = workspace;
		this.settings = settings;

		horizontal_spinner.Value = settings.GetSetting (SettingNames.RESIZE_IMAGE_WIDTH, workspace.ImageSize.Width);
		vertical_spinner.Value = settings.GetSetting (SettingNames.RESIZE_IMAGE_HEIGHT, workspace.ImageSize.Height);
		aspect_checkbox.Active = settings.GetSetting (SettingNames.RESIZE_IMAGE_MAINTAIN_ASPECT, true);
		resampling_radios[Math.Clamp (
			settings.GetSetting (SettingNames.RESIZE_IMAGE_RESAMPLING, 0),
			0,
			resampling_modes.Length - 1)].Active = true;

		// Final initialization: selecting the unit converts the values above.
		if (settings.GetSetting (SettingNames.RESIZE_IMAGE_USE_PERCENTAGE, true))
			percentage_radio.Active = true;
		else
			absolute_radio.Active = true;

		UpdateUnits ();

		horizontal_spinner.GrabFocus ();
	}

	internal static ResizeImageDialog New (IChromeService chrome, IWorkspaceService workspace, ISettingsService settings)
	{
		ResizeImageDialog dialog = NewWithProperties ([]);
		dialog.Configure (chrome, workspace, settings);
		return dialog;
	}

	private void OnDialogResponse (Gtk.Dialog sender, ResponseSignalArgs args)
	{
		if (args.ResponseId != (int) Gtk.ResponseType.Ok)
			return;

		// Save settings for next time
		Size newSize = GetResizeImageOptions ().NewSize;
		settings.PutSetting (SettingNames.RESIZE_IMAGE_MAINTAIN_ASPECT, aspect_checkbox.Active);
		settings.PutSetting (SettingNames.RESIZE_IMAGE_USE_PERCENTAGE, percentage_radio.Active);
		settings.PutSetting (SettingNames.RESIZE_IMAGE_PERCENTAGE, use_percentage ? horizontal_spinner.GetValueAsInt () : 100);
		settings.PutSetting (SettingNames.RESIZE_IMAGE_WIDTH, newSize.Width);
		settings.PutSetting (SettingNames.RESIZE_IMAGE_HEIGHT, newSize.Height);
		settings.PutSetting (SettingNames.RESIZE_IMAGE_RESAMPLING, GetResamplingIndex ());
	}

	private int GetResamplingIndex ()
	{
		int index = Array.FindIndex (resampling_radios, radio => radio.Active);
		return index < 0 ? 0 : index;
	}

	// The modes offered in the dialog, in display order. Bilinear is kept in
	// the enum for the canvas zooming code, but Bicubic supersedes it here.
	private static readonly ResamplingMode[] resampling_modes = [
		ResamplingMode.Bicubic,
		ResamplingMode.NearestNeighbor,
	];

	public ResizeImageOptions GetResizeImageOptions ()
	{
		Size newSize = use_percentage
			? new (
				Width: PercentageToPixels (workspace.ImageSize.Width, horizontal_spinner.GetValueAsInt ()),
				Height: PercentageToPixels (workspace.ImageSize.Height, vertical_spinner.GetValueAsInt ()))
			: new (
				Width: horizontal_spinner.GetValueAsInt (),
				Height: vertical_spinner.GetValueAsInt ());

		ResamplingMode resamplingMode = resampling_modes[GetResamplingIndex ()];
		return new (newSize, resamplingMode);
	}

	private static int PercentageToPixels (int imageSize, int percentage)
	{
		return Math.Max (1, (int) Math.Round (imageSize * (percentage / 100d)));
	}

	private static int PixelsToPercentage (int imageSize, int pixels)
	{
		return Math.Max (1, (int) Math.Round (pixels * 100d / imageSize));
	}

	private static Gtk.Label CreateUnitsLabel ()
	{
		Gtk.Label label = Gtk.Label.New ("%");
		label.AddCssClass (AdwaitaStyles.DimLabel);
		label.Halign = Gtk.Align.Start;
		label.WidthChars = 7;
		return label;
	}

	private void UpdateUnits ()
	{
		string units = use_percentage ? "%" : Translations.GetString ("pixels");

		horizontal_units.SetText (units);
		vertical_units.SetText (units);
	}

	private void OnUnitsChanged (object? sender, EventArgs args)
	{
		bool newUsePercentage = percentage_radio.Active;

		if (newUsePercentage == use_percentage)
			return;

		use_percentage = newUsePercentage;

		// Convert the values currently shown, so the same size stays selected.
		value_changing = true;
		if (use_percentage) {
			horizontal_spinner.Value = PixelsToPercentage (workspace.ImageSize.Width, horizontal_spinner.GetValueAsInt ());
			vertical_spinner.Value = PixelsToPercentage (workspace.ImageSize.Height, vertical_spinner.GetValueAsInt ());
		} else {
			horizontal_spinner.Value = PercentageToPixels (workspace.ImageSize.Width, horizontal_spinner.GetValueAsInt ());
			vertical_spinner.Value = PercentageToPixels (workspace.ImageSize.Height, vertical_spinner.GetValueAsInt ());
		}
		value_changing = false;

		UpdateUnits ();
	}

	private void verticalSpinner_ValueChanged (object? sender, EventArgs e)
	{
		if (value_changing)
			return;

		if (!aspect_checkbox.Active)
			return;

		value_changing = true;
		// The image keeps its aspect ratio when both axes are scaled by the
		// same percentage, so the percentages are simply kept in sync.
		horizontal_spinner.Value = use_percentage
			? vertical_spinner.Value
			: (int) (vertical_spinner.Value * workspace.ImageSize.Width / workspace.ImageSize.Height);
		value_changing = false;
	}

	private void horizontalSpinner_ValueChanged (object? sender, EventArgs e)
	{
		if (value_changing)
			return;

		if (!aspect_checkbox.Active)
			return;

		value_changing = true;
		vertical_spinner.Value = use_percentage
			? horizontal_spinner.Value
			: (int) (horizontal_spinner.Value * workspace.ImageSize.Height / workspace.ImageSize.Width);
		value_changing = false;
	}

	void OnResetButtonClicked (Gtk.Button button, EventArgs eventArgs)
	{
		value_changing = true;
		horizontal_spinner.Value = use_percentage ? 100 : workspace.ImageSize.Width;
		vertical_spinner.Value = use_percentage ? 100 : workspace.ImageSize.Height;
		value_changing = false;
	}
}

