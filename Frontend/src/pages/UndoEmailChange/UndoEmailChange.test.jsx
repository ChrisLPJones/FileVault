import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import UndoEmailChange from "./UndoEmailChange";
import { undoEmailChangeByLinkAPI } from "../../api/accountEmailAPI";
import { getToken, setToken } from "../../utils/auth";
import { makeToken } from "../../test/tokens";

vi.mock("../../api/accountEmailAPI", () => ({ undoEmailChangeByLinkAPI: vi.fn() }));

const renderPage = (search = "?token=abc") =>
    render(
        <MemoryRouter initialEntries={[`/undo-email-change${search}`]}>
            <UndoEmailChange />
        </MemoryRouter>
    );

const click = () => userEvent.click(screen.getByRole("button", { name: /undo the change/i }));

describe("Undo email change page", () => {
    it("sends nothing until the button is clicked, then signs this browser out", async () => {
        undoEmailChangeByLinkAPI.mockResolvedValue({ success: "Your old email address is back." });
        setToken(makeToken());
        renderPage();

        expect(undoEmailChangeByLinkAPI).not.toHaveBeenCalled();
        expect(screen.getByText(/puts the old address back/)).toHaveTextContent("signs you out of every device");
        await click();

        expect(undoEmailChangeByLinkAPI).toHaveBeenCalledExactlyOnceWith("abc");
        expect(await screen.findByRole("status")).toHaveTextContent("Your old email address is back.");
        expect(getToken()).toBeNull();
    });

    it.each([
        [400, "This link is invalid or has expired."],
        [409, "That address is now used by another account."],
    ])("shows the server's %i error and stays signed in", async (status, error) => {
        undoEmailChangeByLinkAPI.mockRejectedValue({ response: { status, data: { error } } });
        setToken(makeToken());
        renderPage();
        await click();

        expect(await screen.findByRole("alert")).toHaveTextContent(error);
        expect(getToken()).not.toBeNull();
    });

    it("explains an incomplete link", () => {
        renderPage("");
        expect(screen.getByRole("alert")).toHaveTextContent("incomplete");
        expect(screen.queryByRole("button")).toBeNull();
    });
});
