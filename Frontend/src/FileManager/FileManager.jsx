// Bundled rather than loaded from Google Fonts, so the Content-Security-Policy can stay "self" only
import "@fontsource-variable/nunito-sans/wght.css";
import "@fontsource-variable/nunito-sans/wght-italic.css";
import Loader from "../components/Loader/Loader";
import Toolbar from "./Toolbar/Toolbar";
import NavigationPane from "./NavigationPane/NavigationPane";
import BreadCrumb from "./BreadCrumb/BreadCrumb";
import FileList from "./FileList/FileList";
import Actions from "./Actions/Actions";
import DetailsPane from "./DetailsPane/DetailsPane";
import { FilesProvider } from "../contexts/FilesContext";
import { FileNavigationProvider } from "../contexts/FileNavigationContext";
import { SelectionProvider, useSelection } from "../contexts/SelectionContext";
import { ClipBoardProvider } from "../contexts/ClipboardContext";
import { LayoutProvider } from "../contexts/LayoutContext";
import { DetailsPaneProvider, useDetailsPane } from "../contexts/DetailsPaneContext";
import { SearchProvider, SearchReveal } from "../contexts/SearchContext";
import { FileViewerProvider } from "../contexts/FileViewerContext";
import FileViewer from "./FileViewer/FileViewer";
import UploadDropZone from "./DropZone/UploadDropZone";
import LocationSync from "../contexts/LocationSync";
import { SearchSwitch } from "./Search/SearchResults";
import { RecycleBinProvider, useRecycleBin } from "../contexts/RecycleBinContext";
import { RecycleBinSwitch } from "./RecycleBin/RecycleBin";
import { useTriggerAction } from "../hooks/useTriggerAction";
import { useColumnResize } from "../hooks/useColumnResize";
import PropTypes from "prop-types";
import { dateStringValidator, urlValidator } from "../validators/propValidators";
import { TranslationProvider } from "../contexts/TranslationProvider";
import { useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { defaultPermissions } from "../constants";
import { formatDate as defaultFormatDate } from "../utils/formatDate";
import { useIsNarrow } from "../hooks/useMediaQuery";
import NavDrawerToggle from "./NavigationPane/NavDrawerToggle";
import "./Mobile.scss";
import "./FileManager.scss";

// The details pane: only the toolbar toggle opens it. While on it shows the selected file (a single
// file, not a folder), or a "Select a file" note so the layout doesn't jump. It isn't used for the
// recycle bin, and on phones (where it is a sheet over the list) only appears with a file.
const DetailsPaneSlot = ({ enabled, ...props }) => {
  const { isDetailsOpen } = useDetailsPane();
  const { selectedFiles } = useSelection();
  const { isBinOpen } = useRecycleBin();
  const isNarrow = useIsNarrow();
  const file = selectedFiles.length === 1 && !selectedFiles[0].isDirectory ? selectedFiles[0] : null;
  if (!enabled || !isDetailsOpen || isBinOpen || (!file && isNarrow)) return null;
  return <DetailsPane file={file} {...props} />;
};

const FileManager = ({
  files,
  filesLoaded = true,
  fileUploadConfig,
  isLoading,
  onCreateFolder,
  onFileUploading = () => {},
  onFileUploaded = () => {},
  onCut,
  onCopy,
  onPaste,
  onRename,
  onDownload,
  onDelete = () => null,
  onLayoutChange = () => {},
  onRefresh,
  onFileOpen = () => {},
  onFolderChange = () => {},
  onSelect,
  onSelectionChange,
  onError = () => {},
  layout = "grid",
  enableFilePreview = true,
  maxFileSize,
  acceptedFileTypes,
  height = "600px",
  width = "100%",
  initialPath = "",
  filePreviewComponent,
  primaryColor = "#6155b4",
  fontFamily = "Nunito Sans Variable, Nunito Sans, sans-serif",
  language = "en-US",
  permissions: userPermissions = {},
  collapsibleNav = false,
  defaultNavExpanded = true,
  className = "",
  style = {},
  formatDate = defaultFormatDate,
  toolbarContainer = null, // optional element to render the toolbar into (e.g. the app header)
}) => {
  const [isNavCompact, setNavCompact] = useState(false);
  const [isNavigationPaneOpen, setNavigationPaneOpen] = useState(defaultNavExpanded);
  // Phones and tablets: the folder tree is a drawer that slides over the files
  const isNarrow = useIsNarrow();
  const [isDrawerOpen, setDrawerOpen] = useState(false);
  const drawerOpen = isNarrow && isDrawerOpen;
  const compactNav = isNavCompact && !isNarrow;
  const triggerAction = useTriggerAction();
  // Files dropped on the file manager, waiting for the upload dialog to take them
  const droppedRef = useRef(null);
  const { containerRef, colSizes, isDragging, handleMouseMove, handleMouseUp, handleMouseDown } =
    useColumnResize(20, 80);
  const customStyles = {
    "--file-manager-font-family": fontFamily,
    "--file-manager-primary-color": primaryColor,
    height,
    width,
  };

  const permissions = useMemo(
    () => ({ ...defaultPermissions, ...userPermissions }),
    [userPermissions]
  );

  return (
    <main
      className={`file-explorer ${toolbarContainer ? "toolbar-external" : ""} ${className}`}
      onContextMenu={(e) => e.preventDefault()}
      style={{ ...customStyles, ...style }}
    >
      <Loader loading={isLoading} />
      <TranslationProvider language={language}>
        <FilesProvider filesData={files} filesLoaded={filesLoaded} onError={onError}>
          <FileNavigationProvider initialPath={initialPath} onFolderChange={onFolderChange}>
            <SelectionProvider
              onDownload={onDownload}
              onSelect={onSelect}
              onSelectionChange={onSelectionChange}
            >
              <ClipBoardProvider onPaste={onPaste} onCut={onCut} onCopy={onCopy}>
                <LayoutProvider layout={layout}>
                <DetailsPaneProvider>
                <RecycleBinProvider>
                <SearchProvider>
                <FileViewerProvider>
                  <SearchReveal />
                  <LocationSync isLoading={isLoading} source={files} />
                  {/* The toolbar can live elsewhere (the app header) but stays inside these providers */}
                  {toolbarContainer
                    ? createPortal(
                        <>
                          {isNarrow && <NavDrawerToggle open={drawerOpen} onToggle={() => setDrawerOpen((open) => !open)} />}
                          <Toolbar
                            onLayoutChange={onLayoutChange}
                            onRefresh={onRefresh}
                            triggerAction={triggerAction}
                            permissions={permissions}
                            enableFilePreview={enableFilePreview}
                          />
                        </>,
                        toolbarContainer
                      )
                    : <Toolbar
                      onLayoutChange={onLayoutChange}
                      onRefresh={onRefresh}
                      triggerAction={triggerAction}
                      permissions={permissions}
                      enableFilePreview={enableFilePreview}
                    />}
                  <section
                    ref={containerRef}
                    onMouseMove={handleMouseMove}
                    onMouseUp={handleMouseUp}
                    className="files-container"
                  >
                    {drawerOpen && <div className="nav-drawer-backdrop" onClick={() => setDrawerOpen(false)} />}
                    <div
                      className={`navigation-pane ${isNavigationPaneOpen ? "open" : "closed"} ${compactNav ? "compact" : ""} ${isNarrow ? "nav-drawer" : ""} ${drawerOpen ? "drawer-open" : ""}`}
                      style={isNarrow ? undefined : compactNav ? { width: "44px" } : { width: colSizes.col1 + "%" }}
                      aria-hidden={isNarrow && !drawerOpen ? true : undefined}
                      // React 18 passes inert through as a string attribute
                      inert={isNarrow && !drawerOpen ? "" : undefined}
                      // In the drawer, choosing a folder or file closes it
                      onClick={(e) => isNarrow && e.target.closest(".sb-folders-list-item, .quick-access-item") && setDrawerOpen(false)}
                      onKeyDown={(e) => drawerOpen && e.key === "Escape" && setDrawerOpen(false)}
                    >
                      <NavigationPane
                        onFileOpen={onFileOpen}
                        compact={compactNav}
                        onToggleCompact={() => (isNarrow ? setDrawerOpen(false) : setNavCompact((prev) => !prev))}
                      />
                      {!compactNav && !isNarrow && <div
                        className={`sidebar-resize ${isDragging ? "sidebar-dragging" : ""}`}
                        onMouseDown={handleMouseDown}
                      />}
                    </div>

                    <div
                      className="folders-preview"
                      style={{ width: (isNavigationPaneOpen && !compactNav && !isNarrow ? colSizes.col2 : 100) + "%" }}
                    >
                      {/* Search results or the recycle bin replace the folder view while showing */}
                      <RecycleBinSwitch onRefresh={onRefresh}>
                      <SearchSwitch>
                      <BreadCrumb
                        collapsibleNav={collapsibleNav}
                        isNavigationPaneOpen={isNavigationPaneOpen}
                        setNavigationPaneOpen={setNavigationPaneOpen}
                      />
                      <FileList
                        isLoading={isLoading}
                        onCreateFolder={onCreateFolder}
                        onRename={onRename}
                        onFileOpen={onFileOpen}
                        onRefresh={onRefresh}
                        enableFilePreview={enableFilePreview}
                        triggerAction={triggerAction}
                        permissions={permissions}
                        formatDate={formatDate}
                      />
                      </SearchSwitch>
                      </RecycleBinSwitch>
                    </div>

                    <DetailsPaneSlot enabled={enableFilePreview} formatDate={formatDate} filePreviewComponent={filePreviewComponent} />
                  </section>

                  <Actions
                    fileUploadConfig={fileUploadConfig}
                    onFileUploading={onFileUploading}
                    onFileUploaded={onFileUploaded}
                    onDelete={onDelete}
                    onRefresh={onRefresh}
                    maxFileSize={maxFileSize}
                    acceptedFileTypes={acceptedFileTypes}
                    triggerAction={triggerAction}
                    permissions={permissions}
                    droppedRef={droppedRef}
                  />
                  <FileViewer onDownload={onDownload} canDownload={permissions.download} />
                  <UploadDropZone permissions={permissions} triggerAction={triggerAction} droppedRef={droppedRef} />
                </FileViewerProvider>
                </SearchProvider>
                </RecycleBinProvider>
                </DetailsPaneProvider>
                </LayoutProvider>
              </ClipBoardProvider>
            </SelectionProvider>
          </FileNavigationProvider>
        </FilesProvider>
      </TranslationProvider>
    </main>
  );
};

FileManager.displayName = "FileManager";

FileManager.propTypes = {
  files: PropTypes.arrayOf(
    PropTypes.shape({
      name: PropTypes.string.isRequired,
      isDirectory: PropTypes.bool.isRequired,
      path: PropTypes.string.isRequired,
      updatedAt: dateStringValidator,
      createdAt: dateStringValidator,
      size: PropTypes.number,
    })
  ).isRequired,
  filesLoaded: PropTypes.bool,
  fileUploadConfig: PropTypes.shape({
    url: urlValidator,
    headers: PropTypes.objectOf(PropTypes.string),
    method: PropTypes.oneOf(["POST", "PUT"]),
  }),
  isLoading: PropTypes.bool,
  onCreateFolder: PropTypes.func,
  onFileUploading: PropTypes.func,
  onFileUploaded: PropTypes.func,
  onRename: PropTypes.func,
  onDelete: PropTypes.func,
  onCut: PropTypes.func,
  onCopy: PropTypes.func,
  onPaste: PropTypes.func,
  onDownload: PropTypes.func,
  onLayoutChange: PropTypes.func,
  onRefresh: PropTypes.func,
  onFileOpen: PropTypes.func,
  onFolderChange: PropTypes.func,
  onSelect: PropTypes.func,
  onSelectionChange: PropTypes.func,
  onError: PropTypes.func,
  layout: PropTypes.oneOf(["grid", "list"]),
  maxFileSize: PropTypes.number,
  enableFilePreview: PropTypes.bool,
  acceptedFileTypes: PropTypes.string,
  height: PropTypes.oneOfType([PropTypes.string, PropTypes.number]),
  width: PropTypes.oneOfType([PropTypes.string, PropTypes.number]),
  initialPath: PropTypes.string,
  filePreviewComponent: PropTypes.func,
  primaryColor: PropTypes.string,
  fontFamily: PropTypes.string,
  language: PropTypes.string,
  permissions: PropTypes.shape({
    create: PropTypes.bool,
    upload: PropTypes.bool,
    move: PropTypes.bool,
    copy: PropTypes.bool,
    rename: PropTypes.bool,
    download: PropTypes.bool,
    delete: PropTypes.bool,
  }),
  collapsibleNav: PropTypes.bool,
  defaultNavExpanded: PropTypes.bool,
  className: PropTypes.string,
  style: PropTypes.object,
  formatDate: PropTypes.func,
  toolbarContainer: PropTypes.instanceOf(typeof Element === "undefined" ? Object : Element),
};

export default FileManager;
