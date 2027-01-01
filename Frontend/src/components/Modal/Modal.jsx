import { MdClose } from "react-icons/md";
import { useEffect, useLayoutEffect, useRef } from "react";
import { useTranslation } from "../../contexts/TranslationProvider";
import "./Modal.scss";

const Modal = ({
  children,
  show,
  setShow,
  heading,
  dialogWidth = "25%",
  contentClassName = "",
  closeButton = true,
}) => {
  const modalRef = useRef(null);
  const t = useTranslation();

  const handleKeyDown = (e) => {
    if (e.key === "Escape") {
      // Only the dialog closes: the app's own Escape would also clear the selection, taking the
      // toolbar button that opened it (and so the place focus returns to) with it
      e.stopPropagation();
      setShow(false);
    }
  };

  // The browser's own Escape (focus fell out of the dialog, say) closes it without a key press
  // reaching it: tell the app. A file input inside fires "cancel" too, which isn't ours.
  const handleCancel = (e) => {
    if (e.target !== e.currentTarget) return;
    e.preventDefault();
    setShow(false);
  };

  useEffect(() => {
    if (show) {
      modalRef.current.showModal();
    } else {
      modalRef.current.close();
    }
  }, [show]);

  // Some dialogs are removed in the same render that hides them, so the effect above never runs.
  // Closing on the way out, while still in the page, gives focus back to what had it before.
  useLayoutEffect(() => {
    const dialog = modalRef.current;
    return () => dialog.close?.(); // jsdom has no close()
  }, []);

  return (
    <dialog
      ref={modalRef}
      className={`fm-modal dialog ${contentClassName}`}
      style={{ width: dialogWidth }}
      onKeyDown={handleKeyDown}
      onCancel={handleCancel}
    >
      <div className="fm-modal-header">
        <span className="fm-modal-heading">{heading}</span>
        {closeButton && (
          <MdClose
            size={18}
            onClick={() => setShow(false)}
            className="close-icon"
            title={t("close")}
          />
        )}
      </div>
      {children}
    </dialog>
  );
};

export default Modal;
