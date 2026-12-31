import { describe, expect, it, vi } from "vitest";
import { act, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { ClipBoardProvider, useClipBoard } from "./ClipboardContext";

vi.mock("./SelectionContext", () => ({
    useSelection: () => ({ selectedFiles: [{ _id: "1", name: "a.txt" }], setSelectedFiles: vi.fn() }),
}));

const Probe = () => {
    const { handleCutCopy, handlePasting } = useClipBoard();
    return (
        <>
            <button onClick={() => handleCutCopy(false)}>copy</button>
            <button onClick={() => handlePasting(null)}>paste</button>
        </>
    );
};

describe("Paste", () => {
    it("is ignored while the last one is still running", async () => {
        const finishes = [];
        const onPaste = vi.fn(() => new Promise((resolve) => finishes.push(resolve)));
        render(
            <ClipBoardProvider onPaste={onPaste}>
                <Probe />
            </ClipBoardProvider>
        );
        const paste = screen.getByRole("button", { name: "paste" });
        await userEvent.click(screen.getByRole("button", { name: "copy" }));

        await userEvent.click(paste);
        await userEvent.click(paste);
        expect(onPaste).toHaveBeenCalledTimes(1);

        await act(async () => finishes[0]());
        await userEvent.click(paste);
        expect(onPaste).toHaveBeenCalledTimes(2);
    });
});
