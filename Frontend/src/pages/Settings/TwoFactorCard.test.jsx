import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import TwoFactorCard from "./TwoFactorCard";
import { enableTwoFactorAPI, getTwoFactorStatusAPI, startTwoFactorSetupAPI } from "../../api/securityAPI";

vi.mock("../../api/securityAPI", () => ({
    getTwoFactorStatusAPI: vi.fn(),
    startTwoFactorSetupAPI: vi.fn(),
    enableTwoFactorAPI: vi.fn(),
    disableTwoFactorAPI: vi.fn(),
    regenerateRecoveryCodesAPI: vi.fn(),
}));

vi.mock("qrcode", () => ({ default: { toDataURL: async () => "data:image/png;base64," } }));

const usernameField = (container) => container.querySelector('input[autocomplete="username"]');

describe("Two-factor password forms", () => {
    it("include the account email as a hidden username field", async () => {
        getTwoFactorStatusAPI.mockResolvedValue({ enabled: false, recoveryCodesLeft: 0 });
        const { container } = render(<TwoFactorCard email="me@example.com" />);

        await userEvent.click(await screen.findByRole("button", { name: /set up|turn on|enable/i }));
        const field = usernameField(container);
        expect(field).toHaveValue("me@example.com");
        expect(field).toHaveAttribute("name", "username");
        expect(field).toHaveAttribute("readonly");
        expect(field.closest("form")).toContainElement(screen.getByLabelText("Password"));
    });
});

describe("Turning two-factor on", () => {
    const turnOn = async (result) => {
        getTwoFactorStatusAPI.mockResolvedValue({ enabled: false, recoveryCodesLeft: 0 });
        startTwoFactorSetupAPI.mockResolvedValue({ secret: "JBSWY3DPEHPK3PXP", otpAuthUri: "otpauth://totp/x" });
        enableTwoFactorAPI.mockResolvedValue({ recoveryCodes: ["aaaa-bbbb-cccc"], otherSessionsSignedOut: 0, ...result });
        render(<TwoFactorCard email="me@example.com" />);

        await userEvent.click(await screen.findByRole("button", { name: "Set up two-factor authentication" }));
        await userEvent.type(screen.getByLabelText("Password"), "Passw0rd");
        await userEvent.click(screen.getByRole("button", { name: "Continue" }));
        await userEvent.type(await screen.findByLabelText("Code from your authenticator app"), "123456");
        await userEvent.click(screen.getByRole("button", { name: "Turn on" }));
        await screen.findByRole("list", { name: "Recovery codes" });
    };

    it("warns beside the recovery codes when other devices couldn't be signed out", async () => {
        await turnOn({ otherSessionsFailed: true });

        expect(screen.getByRole("alert")).toHaveTextContent(
            "Couldn't sign out your other devices. Do it under \"Where you're logged in\".");

        await userEvent.click(screen.getByRole("button", { name: "I've saved them" }));
        expect(screen.queryByRole("alert")).toBeNull();
    });

    it.each([{ otherSessionsFailed: false }, {}])("has no warning with %o", async (result) => {
        await turnOn(result);

        expect(screen.queryByRole("alert")).toBeNull();
    });
});
