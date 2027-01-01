# File manager UI

The file manager on the dashboard is adapted from
[@cubone/react-file-manager](https://github.com/Saifullah-dev/react-file-manager)
by Saifullah Zubair, used under the MIT License (reproduced below).

## Which code came from it

Copied from the package and then modified for FileVault:

- `src/FileManager/` (toolbar, breadcrumb, navigation pane, file list, actions)
- `src/contexts/` (files, navigation, selection, clipboard, layout, translation)
- `src/components/` (except `ProtectedRoute`, `PublicRoute` and `ServerStatus`)
- `src/hooks/`, `src/validators/`, `src/constants/`, `src/locales/`
- `src/utils/` (except `auth.js` and `passwordRules.js`)

## FileVault changes

- Uploads send the JWT and refresh it before it expires; upload errors show the server's message
  (e.g. storage quota exceeded); duplicate names are numbered by the server
- Downloads and previews load through the authenticated API client, by file ID
- Rename waits for the API instead of removing the item first
- The toolbar renders in the app's top bar (`toolbarContainer` prop), with view and refresh kept
  on the right while items are selected
- The preview dialog was replaced by a details pane on the right (`DetailsPane/`): name, type,
  size, created/modified dates and a preview of the selected file
- The details pane is switched on and off only by a toolbar toggle (in the "⋯" menu on phones), which
  the `enableFilePreview` prop gates; selecting or opening a file doesn't open it. While on it shows
  the selected file, or "Select a file to preview"; the choice is kept in `localStorage`
- Opening a file (double-click, Enter, context menu Open) shows it in a full-screen viewer
  (`FileViewer/`, state in `contexts/FileViewerContext.jsx`) with previous/next through the open
  folder's files in the list's order. Folders still navigate. Type detection and loading are shared
  with the details pane (`preview/previewKind.js`, `preview/useFileContent.js`); SVG is only ever an
  `<img>`, text is plain text in a `<pre>`, and requests are aborted when moving on
- Files dragged from the computer onto the file manager upload into the open folder
  (`DropZone/UploadDropZone.jsx`): a full-area overlay shows, and the dropped items are queued in the
  upload dialog (same checks, quota pre-check and progress). Not available in the recycle bin,
  search results, without the upload permission, or while a dialog is open
- Desktop-style file and folder icons (`components/FileTypeIcon`)
- Collapsible folder tree with the account menu at the bottom (`NavigationPane/NavUser.jsx`)
- "Folders" is a collapsible section like Favourites and Recent (`NavigationPane/NavSection.jsx`,
  state kept in `localStorage` by `useNavSections.js`); the icons-only pane always shows the tree
- The open folder, the recycle bin and search results are in the address (`?folder=`, `bin=1`, `q=`;
  `contexts/LocationSync.jsx`), so browser back/forward and refresh work; "Back to files" returns to
  the last folder (cleared on logout). The app no longer passes `onFolderChange` or `initialPath` to
  the file manager: LocationSync owns the location. Clearing a search steps back to the entry it
  started from when that was the same place. The tree opens every ancestor of the open folder and
  highlights no folder while the recycle bin or search results show
- Uploads that don't fit in the space left in the quota are refused per file before they start
  (`utils/uploadSpace.js`, usage shared through `contexts/UsageContext.jsx`)
- Colours come from the app's light/dark theme and accent colour (`src/styles/theme.css`)
- The top bar follows the theme (light bar in light mode), so the toolbar and search box in it use the
  `--fv-header-*` variables (`Mobile.scss`, `Search/SearchResults.scss`)
- Recycle bin: tooltips on "Delete permanently" and "Empty bin" (`RecycleBin/`)
- Folder pane order: "Folders" heading and tree first, then Favourites and Recent; Shared links and then the recycle bin at the bottom (`NavigationPane/NavigationPane.jsx`)
- Removed the unused `filePreviewPath` prop
- Dialogs keep a usable width on phones; selection checkboxes are named after their file; the
  section buttons of the folder pane name the part they control (`aria-controls`)

Some of this code still syncs state from props inside effects, which
eslint-plugin-react-hooks v7 reports; see the override in `eslint.config.js`.

## License

MIT License

Copyright (c) 2024 Saifullah Zubair

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
