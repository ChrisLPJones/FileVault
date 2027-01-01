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

describe("Share page that can't be opened", () => {
    const openRefused = async (status, error) => {
        getPublicShareAPI.mockRejectedValue({ response: { status, data: { error } } });
        render(
            <MemoryRouter initialEntries={["/s/abc"]}>
                <Routes>
                    <Route path="/s/:token" element={<SharePage />} />
                </Routes>
            </MemoryRouter>
        );
        return await screen.findByRole("alert");
    };

    it("says to try again, not to ask for a new link, when the link is only busy", async () => {
        const alert = await openRefused(429, "Please try again in a moment.");

        expect(alert).toHaveTextContent("Please try again in a moment.");
        expect(screen.getByRole("heading")).toHaveTextContent("Link busy");
        expect(screen.queryByText(/new link/)).toBeNull();
    });

    it("doesn't blame the link when the server can't be reached", async () => {
        getPublicShareAPI.mockRejectedValue({ isAxiosError: true, code: "ERR_NETWORK", message: "Network Error" });
        render(
            <MemoryRouter initialEntries={["/s/abc"]}>
                <Routes>
                    <Route path="/s/:token" element={<SharePage />} />
                </Routes>
            </MemoryRouter>
        );

        expect(await screen.findByRole("alert")).toHaveTextContent("Can't reach the server");
        expect(screen.getByRole("heading")).toHaveTextContent("Couldn't open the link");
        expect(screen.queryByText(/new link/)).toBeNull();
    });

    it("says to ask for a new link when it has gone", async () => {
        await openRefused(404, "Not found");

        expect(screen.getByRole("heading")).toHaveTextContent("Link unavailable");
        expect(screen.getByText(/Ask the person who shared it for a new link/)).toBeInTheDocument();
    });
});
