import { describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import SharePage from "./SharePage";
import { getPublicShareAPI } from "../../api/shareAPI";

vi.mock("../../api/shareAPI", () => ({
    getPublicShareAPI: vi.fn(),
    shareDownloadUrl: (token) => `https://api.test/s/${token}/download`,
    unlockShareAPI: vi.fn(),
}));

const open = async () => {
    getPublicShareAPI.mockResolvedValue({ name: "album", isDirectory: true, size: 3, files: [] });
    render(
        <MemoryRouter initialEntries={["/s/abc"]}>
            <Routes>
                <Route path="/s/:token" element={<SharePage />} />
            </Routes>
        </MemoryRouter>
    );
    return await screen.findByRole("button", { name: "Download as zip" });
};

// jsdom can't post a form, so the answer arriving in the frame is played by firing its load event
const frame = () => screen.getByTitle("Download");

describe("Share page download", () => {
    it("says when the download didn't start: an error answer loads into the hidden frame", async () => {
        vi.spyOn(HTMLFormElement.prototype, "submit").mockImplementation(() => {});
        const button = await open();
        fireEvent.load(frame()); // the empty frame's own load, before anything was asked for
        expect(screen.queryByRole("alert")).toBeNull();

        await userEvent.click(button);
        expect(screen.getByRole("status")).toHaveTextContent("Your download should start in a moment");
        fireEvent.load(frame());

        expect(screen.getByRole("alert")).toHaveTextContent("The download couldn't start");
        expect(screen.queryByRole("status")).toBeNull();

        await userEvent.click(button);
        expect(screen.queryByRole("alert")).toBeNull();
    });
});
