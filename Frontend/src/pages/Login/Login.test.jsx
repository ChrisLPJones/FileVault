import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import Login from "./Login";
import { login } from "../../services/Auth";
import { resendVerificationByEmailAPI } from "../../api/accountEmailAPI";
import { getToken, hasSessionHint } from "../../utils/auth";
import { makeToken } from "../../test/tokens";

vi.mock("../../services/Auth", () => ({ login: vi.fn() }));
vi.mock("../../api/accountEmailAPI", () => ({ resendVerificationByEmailAPI: vi.fn() }));
// The server status banner polls the API; not part of these tests
vi.mock("../../components/ServerStatus", () => ({ default: () => null }));
vi.mock("./TwoFactorStep", () => ({
    default: ({ onSuccess }) => <button onClick={() => onSuccess(twoFactorToken)}>Finish 2FA</button>,
}));

const loginToken = makeToken();
const twoFactorToken = makeToken();

const renderLogin = (state) =>
    render(
        <MemoryRouter initialEntries={[{ pathname: "/login", state }]}>
            <Routes>
                <Route path="/login" element={<Login />} />
                <Route path="/dashboard" element={<p>Dashboard page</p>} />
                <Route path="/confirm-email" element={<p>Confirm email page</p>} />
            </Routes>
        </MemoryRouter>
    );

const email = () => screen.getByLabelText("Email address");
const password = () => screen.getByLabelText("Password");
const submit = () => userEvent.click(screen.getByRole("button", { name: "Log in" }));

// Mocks are reset between tests by restoreMocks (vite.config.js). Calling mockReset or mockClear here
// makes Vitest 5.0 report the rejection in the network-error test as a failure even though it's caught.

describe("Login form", () => {
    it("requires an email and a password before contacting the server", async () => {
        renderLogin();
        await submit();

        expect(screen.getByText("Enter your email address")).toBeInTheDocument();
        expect(screen.getByText("Password is required")).toBeInTheDocument();
        expect(email()).toHaveAttribute("aria-invalid", "true");
        expect(email()).toHaveAccessibleDescription("Enter your email address");
        expect(login).not.toHaveBeenCalled();
    });

    it("treats a blank (spaces only) email as missing", async () => {
        renderLogin();
        await userEvent.type(email(), "   ");
        await userEvent.type(password(), "Secret123");
        await submit();

        expect(screen.getByText("Enter your email address")).toBeInTheDocument();
        expect(screen.queryByText("Password is required")).toBeNull();
        expect(login).not.toHaveBeenCalled();
    });

    it("clears a field's error as soon as it is edited", async () => {
        renderLogin();
        await submit();
        await userEvent.type(email(), "a");

        expect(screen.queryByText("Enter your email address")).toBeNull();
        expect(screen.getByText("Password is required")).toBeInTheDocument();
    });

    it("logs in with the trimmed email, stores the token and opens the files", async () => {
        login.mockResolvedValue({ status: 200, data: { success: loginToken } });
        renderLogin();
        await userEvent.type(email(), "  alex@example.com ");
        await userEvent.type(password(), "Passw0rd");
        await submit();

        expect(login).toHaveBeenCalledWith("alex@example.com", "Passw0rd");
        expect(await screen.findByText("Dashboard page")).toBeInTheDocument();
        expect(getToken()).toBe(loginToken);
        expect(hasSessionHint()).toBe(true);
        expect(localStorage.getItem("token")).toBeNull();
    });

    it("returns to the page the visitor came from, if it is inside the app", async () => {
        login.mockResolvedValue({ status: 200, data: { success: loginToken } });
        renderLogin({ from: "/confirm-email?token=abc" });
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "Passw0rd");
        await submit();

        expect(await screen.findByText("Confirm email page")).toBeInTheDocument();
    });

    it.each(["//evil.example/confirm-email", "https://evil.example", "/\\evil.example", "/\t/evil.example"])(
        "ignores an outside return path (%s)", async (from) => {
            login.mockResolvedValue({ status: 200, data: { success: loginToken } });
            renderLogin({ from });
            await userEvent.type(email(), "alex@example.com");
            await userEvent.type(password(), "Passw0rd");
            await submit();

            expect(await screen.findByText("Dashboard page")).toBeInTheDocument();
        });

    it("keeps the token from the two-factor step in memory and sets the session hint", async () => {
        login.mockResolvedValue({ status: 200, data: { twoFactorRequired: true, challengeToken: "challenge" } });
        renderLogin();
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "Passw0rd");
        await submit();
        expect(getToken()).toBeNull();

        await userEvent.click(await screen.findByRole("button", { name: "Finish 2FA" }));
        expect(await screen.findByText("Dashboard page")).toBeInTheDocument();
        expect(getToken()).toBe(twoFactorToken);
        expect(hasSessionHint()).toBe(true);
    });

    it("tells a suspended account's owner it is suspended, without offering to resend a confirmation", async () => {
        login.mockResolvedValue({ status: 403, data: { error: "This account has been suspended", suspended: true } });
        renderLogin();
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "Passw0rd");
        await submit();

        const alert = await screen.findByRole("alert");
        expect(alert).toHaveTextContent("This account has been suspended");
        expect(alert).toHaveTextContent("Contact an administrator");
        expect(screen.queryByRole("button", { name: "Resend confirmation email" })).toBeNull();
        expect(getToken()).toBeNull();
    });

    it("drops the suspended hint when a later attempt fails for another reason", async () => {
        login.mockResolvedValueOnce({ status: 403, data: { error: "This account has been suspended", suspended: true } });
        login.mockImplementationOnce(async () => {
            throw new Error("Network Error");
        });
        renderLogin();
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "Passw0rd");
        await submit();
        expect(await screen.findByRole("alert")).toHaveTextContent("Contact an administrator");

        await submit();
        await screen.findByText(/Can't reach the server/);
        expect(screen.getByRole("alert")).not.toHaveTextContent("Contact an administrator");
    });

    it("shows the server's error, e.g. a wrong password", async () => {
        login.mockResolvedValue({ status: 401, data: { error: "Invalid email or password" } });
        renderLogin();
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "wrong");
        await submit();

        const alert = await screen.findByRole("alert");
        expect(alert).toHaveTextContent("Invalid email or password");
        expect(alert).toHaveClass("danger");
        expect(screen.getByRole("button", { name: "Log in" })).toBeEnabled();
        expect(getToken()).toBeNull();
        expect(hasSessionHint()).toBe(false);
    });

    it("offers to resend the confirmation email after any refused sign-in", async () => {
        login.mockResolvedValue({ status: 401, data: { error: "Invalid email or password" } });
        resendVerificationByEmailAPI.mockResolvedValue({ success: "Sent, if the account needs it" });
        renderLogin();
        await userEvent.type(email(), " alex@example.com ");
        await userEvent.type(password(), "Passw0rd");
        await submit();

        expect(await screen.findByText("Just signed up? Confirm your email first.")).toHaveClass("neutral");
        await userEvent.click(screen.getByRole("button", { name: "Resend confirmation email" }));

        expect(resendVerificationByEmailAPI).toHaveBeenCalledWith("alex@example.com");
        expect(await screen.findByRole("status")).toHaveTextContent("Sent, if the account needs it");
    });

    it("doesn't offer it when the sign-in was not tried", async () => {
        login.mockResolvedValue({ status: 429, data: { error: "Too many attempts. Please try again later." } });
        renderLogin();
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "Passw0rd");
        await submit();

        expect(await screen.findByRole("alert")).toHaveTextContent("Too many attempts");
        expect(screen.queryByRole("button", { name: "Resend confirmation email" })).toBeNull();
    });

    it("says when the server can't be reached", async () => {
        login.mockImplementation(async () => {
            throw new Error("Network Error");
        });
        renderLogin();
        await userEvent.type(email(), "alex@example.com");
        await userEvent.type(password(), "Passw0rd");
        await submit();

        expect(await screen.findByRole("alert")).toHaveTextContent("Can't reach the server");
    });

    it("confirms a new account until the first attempt", async () => {
        renderLogin({ registrationSuccess: true });
        expect(screen.getByRole("status")).toHaveTextContent("Check your email to finish signing up");

        await submit();
        expect(screen.queryByRole("status")).toBeNull();
    });
});

describe("Login during a wait after wrong attempts", () => {
    it("says how long to wait, and doesn't offer the confirmation email", async () => {
        login.mockResolvedValue({ status: 429, data: { error: "Too many attempts. Try again in 2 minutes." } });
        renderLogin();
        await userEvent.type(email(), "jo@example.com");
        await userEvent.type(password(), "secret");
        await submit();

        expect(await screen.findByRole("alert")).toHaveTextContent("Too many attempts. Try again in 2 minutes.");
        expect(screen.queryByRole("button", { name: "Resend confirmation email" })).not.toBeInTheDocument();
    });
});
