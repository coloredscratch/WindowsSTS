# WindowsSTS

**Circle to Search for Windows.** Press **Win + Space**, drag over what you want to search, and see Google Lens results beside your work.

![WindowsSTS demo showing a screen selection, a live Google Lens result, and the solution scrolling in the pinned popup](docs/media/windowssts-live-demo.gif)

[**Download for Windows**](https://github.com/coloredscratch/WindowsSTS/releases/download/v0.1.3/WindowsSTS-Setup-0.1.3.exe) · [All releases](https://github.com/coloredscratch/WindowsSTS/releases)

## How it works

1. Press **Win + Space** and drag a box around part of your screen. Release to search.
2. Drag a corner handle to refine the crop and search again in the same popup.
3. Click **Pin** to keep the results above your other apps. Press **Esc** to clear the selection and dimmer, or click **X** to close the results.

| Select an area | Keep the answer beside your work |
| --- | --- |
| ![A rounded, editable selection around a sample equation on the dimmed desktop](docs/media/selection.png) | ![Google Lens shows the solution in the pinned WindowsSTS popup beside the original equation](docs/media/pinned-results.png) |

The demo sends a screenshot of the sample equation to Google Lens, then scrolls through the live result in the pinned popup.

## Desktop demo

This recording shows WindowsSTS searching a selection from a Wikipedia article, refining the crop, and keeping the Lens results open beside the page.

[![WindowsSTS selecting text from a Wikipedia page and opening live Google Lens results beside it](docs/media/windowssts-desktop-demo.gif)](docs/media/windowssts-desktop-demo.mp4)

[Watch the full 29-second recording (MP4)](docs/media/windowssts-desktop-demo.mp4)

## Install

Run the installer on Windows 10 or 11. It adds a Start menu shortcut for your Windows account. Launch WindowsSTS and look for the colorful magnifying glass in the system tray. The tray menu also has **Start with Windows**.

For portable use, download the ZIP from the [release page](https://github.com/coloredscratch/WindowsSTS/releases/latest), extract it, and run `Start-WindowsSTS.vbs`.

WindowsSTS sends the selected crop to Google Lens when you release the selection. It is an independent app.
