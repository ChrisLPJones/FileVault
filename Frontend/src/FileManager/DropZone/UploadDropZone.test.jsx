import { describe, expect, it, vi } from "vitest";
import { createEvent, fireEvent, render } from "@testing-library/react";
import UploadDropZone from "./UploadDropZone";

vi.mock("../../contexts/FileNavigationContext", () => ({ useFileNavigation: () => ({ currentFolder: null }) }));
vi.mock("../../contexts/FilesContext", () => ({ useFiles: () => ({ onError: vi.fn() }) }));
vi.mock("../../contexts/RecycleBinContext", () => ({ useRecycleBin: () => ({ isBinOpen: false }) }));
vi.mock("../../contexts/SearchContext", () => ({ useSearch: () => ({ term: "" }) }));
vi.mock("../../contexts/TranslationProvider", () => ({ useTranslation: () => (key) => key }));

const dragOver = (target) => {
    const dataTransfer = { types: ["Files"], dropEffect: "copy" };
    const event = createEvent.dragOver(target, { dataTransfer });
    fireEvent(target, event);
    return { event, dataTransfer };
};

describe("Dragging files from the computer", () => {
    it("shows the copy cursor over the file manager and not outside it (the viewer)", () => {
        const { container } = render(
            <div data-testid="host">
                <UploadDropZone permissions={{ upload: true }} triggerAction={{ isActive: false }} droppedRef={{ current: null }} />
            </div>
        );

        const inside = dragOver(container.firstChild);
        expect(inside.dataTransfer.dropEffect).toBe("copy");

        const outside = dragOver(document.body);
        expect(outside.dataTransfer.dropEffect).toBe("none");
        // Still taken, so the browser can't open the file and leave the app
        expect(outside.event.defaultPrevented).toBe(true);
    });
});
