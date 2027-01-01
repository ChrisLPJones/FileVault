import Modal from "../../components/Modal/Modal";
import DeleteAction from "./Delete/Delete.action";
import UploadFileAction from "./UploadFile/UploadFile.action";
import ShareAction from "./Share/Share.action";
import { useShortcutHandler } from "../../hooks/useShortcutHandler";
import { useTranslation } from "../../contexts/TranslationProvider";

const Actions = ({
  fileUploadConfig,
  onFileUploading,
  onFileUploaded,
  onDelete,
  onRefresh,
  maxFileSize,
  acceptedFileTypes,
  triggerAction,
  permissions,
  droppedRef,
}) => {
  const t = useTranslation();

  // Triggers all the keyboard shortcuts based actions
  useShortcutHandler(triggerAction, onRefresh, permissions);

  const actionTypes = {
    uploadFile: {
      title: t("upload"),
      component: (
        <UploadFileAction
          fileUploadConfig={fileUploadConfig}
          maxFileSize={maxFileSize}
          acceptedFileTypes={acceptedFileTypes}
          onFileUploading={onFileUploading}
          onFileUploaded={onFileUploaded}
          onClose={triggerAction.close}
          takeDropped={() => {
            const items = droppedRef?.current ?? null;
            if (droppedRef) droppedRef.current = null;
            return items;
          }}
        />
      ),
      // A share of the screen, but never so narrow on a phone that the buttons don't fit
      width: "max(35%, min(360px, 94vw))",
    },
    delete: {
      title: t("delete"),
      component: <DeleteAction triggerAction={triggerAction} onDelete={onDelete} />,
      width: "max(25%, min(340px, 94vw))",
    },
    share: {
      title: t("share"),
      component: <ShareAction triggerAction={triggerAction} />,
      width: "min(460px, 94vw)",
    },
  };

  // Worked out on each render, so an open dialog always has the current props
  const activeAction = triggerAction.isActive ? actionTypes[triggerAction.actionType] : null;

  if (activeAction) {
    return (
      <Modal
        heading={activeAction.title}
        show={triggerAction.isActive}
        setShow={triggerAction.close}
        dialogWidth={activeAction.width}
      >
        {activeAction?.component}
      </Modal>
    );
  }
};

export default Actions;
