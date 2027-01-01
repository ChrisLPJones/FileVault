import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import TwoFactorStep from "./TwoFactorStep";
import { loginTwoFactor } from "../../services/Auth";

vi.mock("../../services/Auth", () => ({ loginTwoFactor: vi.fn() }));

describe("Two-factor step during a wait after wrong codes", () => {
    it("says how long to wait and keeps the code form, so it can be tried again", async () => {
        loginTwoFactor.mockResolvedValue({ status: 429, data: { error: "Too many attempts. Try again in less than a minute." } });
        render(<TwoFactorStep challengeToken="challenge" onSuccess={vi.fn()} onRestart={vi.fn()} />);

        await userEvent.type(screen.getByLabelText("6-digit code"), "123456");
        await userEvent.click(screen.getByRole("button", { name: "Verify" }));

        expect(await screen.findByRole("alert")).toHaveTextContent("Too many attempts. Try again in less than a minute.");
        expect(screen.getByLabelText("6-digit code")).toBeInTheDocument();
    });
});
