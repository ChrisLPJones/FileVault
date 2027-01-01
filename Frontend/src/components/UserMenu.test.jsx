import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import UserMenu from "./UserMenu";
import { getSiteInfoAPI } from "../api/siteAPI";
import { resetSiteInfo } from "../hooks/useSiteInfo";

vi.mock("../api/siteAPI", () => ({ getSiteInfoAPI: vi.fn() }));
vi.mock("../hooks/useUserProfile", () => ({
    useUserProfile: () => ({ name: "Alex Morgan", email: "alex@example.com", imageUrl: null, isAdmin: false }),
}));

const openMenu = async () => {
    render(<MemoryRouter><UserMenu /></MemoryRouter>);
    await userEvent.click(screen.getByRole("button", { name: /Account menu/ }));
};

// jsdom has no ResizeObserver (the open menu follows its button with one)
beforeEach(() => {
    vi.stubGlobal("ResizeObserver", class { observe() {} disconnect() {} });
    resetSiteInfo();
});

describe("Privacy link in the account menu", () => {
    it("is there on a hosted site", async () => {
        getSiteInfoAPI.mockResolvedValue({ privacy: { inactiveDays: 30 } });
        await openMenu();

        expect(await screen.findByRole("menuitem", { name: "Privacy" })).toHaveAttribute("href", "/privacy");
    });

    it("isn't there on a self-hosted install", async () => {
        getSiteInfoAPI.mockResolvedValue({ privacy: null });
        await openMenu();

        await waitFor(() => expect(getSiteInfoAPI).toHaveBeenCalled());
        expect(screen.queryByRole("menuitem", { name: "Privacy" })).toBeNull();
    });
});
