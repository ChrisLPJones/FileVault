import { describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen } from "@testing-library/react";
import Modal from "./Modal";

describe("Modal", () => {
    it("keeps Escape to itself, so nothing behind it reacts too", () => {
        HTMLDialogElement.prototype.showModal = vi.fn();
        const setShow = vi.fn();
        const behind = vi.fn();
        window.addEventListener("keydown", behind);
        render(<Modal show setShow={setShow} heading="Delete">Sure?</Modal>);

        fireEvent.keyDown(screen.getByText("Sure?"), { key: "Escape" });

        expect(setShow).toHaveBeenCalledWith(false);
        expect(behind).not.toHaveBeenCalled();
        window.removeEventListener("keydown", behind);
        delete HTMLDialogElement.prototype.showModal;
    });

    it("tells the app when the browser closes it by itself, but not for a file input's cancel", () => {
        HTMLDialogElement.prototype.showModal = vi.fn();
        const setShow = vi.fn();
        render(<Modal show setShow={setShow} heading="Upload"><input type="file" aria-label="File" /></Modal>);

        fireEvent(screen.getByLabelText("File"), new Event("cancel", { bubbles: true }));
        expect(setShow).not.toHaveBeenCalled();

        const event = new Event("cancel", { cancelable: true });
        fireEvent(screen.getByLabelText("File").closest("dialog"), event);
        expect(setShow).toHaveBeenCalledTimes(1);
        expect(setShow).toHaveBeenCalledWith(false);
        expect(event.defaultPrevented).toBe(true);
        delete HTMLDialogElement.prototype.showModal;
    });

    it("closes its dialog when it is removed while open, so focus goes back", () => {
        // jsdom has no modal dialogs
        const showModal = (HTMLDialogElement.prototype.showModal = vi.fn());
        const close = (HTMLDialogElement.prototype.close = vi.fn(function () {
            // The dialog must still be in the page for the browser to restore focus
            expect(this.isConnected).toBe(true);
        }));
        const setShow = vi.fn();
        const { unmount } = render(<Modal show setShow={setShow} heading="Delete">Sure?</Modal>);
        expect(showModal).toHaveBeenCalled();

        unmount();

        expect(close).toHaveBeenCalledTimes(1);
        expect(setShow).not.toHaveBeenCalled();
        delete HTMLDialogElement.prototype.showModal;
        delete HTMLDialogElement.prototype.close;
    });
});
