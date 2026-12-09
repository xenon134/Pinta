//
// ResizeSelectionAction.cs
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
using Pinta.Core;

namespace Pinta.Actions;

internal sealed class ResizeSelectionAction : IActionHandler
{
	private readonly EditActions edit;
	private readonly IChromeService chrome;
	private readonly IWorkspaceService workspace;
	private readonly ISettingsService settings;

	internal ResizeSelectionAction (
		EditActions edit,
		IChromeService chrome,
		IWorkspaceService workspace,
		ISettingsService settings)
	{
		this.edit = edit;
		this.chrome = chrome;
		this.workspace = workspace;
		this.settings = settings;
	}

	void IActionHandler.Initialize ()
	{
		edit.ResizeSelection.Activated += Activated;
	}

	void IActionHandler.Uninitialize ()
	{
		edit.ResizeSelection.Activated -= Activated;
	}

	private async void Activated (object sender, EventArgs e)
	{
		Document document = workspace.ActiveDocument;

		if (!document.Selection.Visible)
			return;

		RectangleD bounds = document.Selection.GetBounds ();
		if (bounds.Width < 1 || bounds.Height < 1)
			return;

		ResizeImageOptions? response = await PromptResize ();
		if (!response.HasValue) return;

		ResizeImageOptions resizing = response.Value;

		RectangleD newBounds = new (
			bounds.X + (bounds.Width - resizing.NewSize.Width) / 2,
			bounds.Y + (bounds.Height - resizing.NewSize.Height) / 2,
			resizing.NewSize.Width,
			resizing.NewSize.Height);

		document.ResizeSelection (newBounds, resizing.ResamplingMode);
	}

	private async Task<ResizeImageOptions?> PromptResize ()
	{
		using ResizeImageDialog dialog = ResizeImageDialog.New (chrome, workspace, settings, selection: true);
		try {
			Gtk.ResponseType response = await dialog.RunAsync ();
			if (response != Gtk.ResponseType.Ok) return null;
			return dialog.GetResizeImageOptions ();
		} finally {
			dialog.Destroy ();
		}
	}
}
