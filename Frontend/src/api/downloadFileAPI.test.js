import { describe, expect, it, vi } from "vitest";
import { api, getErrorMessage } from "./api";
import { downloadFile } from "./downloadFileAPI";

describe("downloading a zip", () => {
    it("gives the server's message when the download is refused", async () => {
        const message = "You already have zip downloads running. Please wait for one to finish.";
        const refused = Object.assign(new Error("Request failed with status code 429"), {
            response: { status: 429, data: new Blob([JSON.stringify({ error: message })], { type: "application/json" }) },
        });
        vi.spyOn(api, "post").mockRejectedValue(refused);

        const error = await downloadFile([{ _id: "a", isDirectory: true, name: "album" }]).catch((err) => err);

        expect(getErrorMessage(error)).toBe(message);
    });
});

describe("downloading one file", () => {
    it("gives the server's message when the download is refused", async () => {
        const refused = Object.assign(new Error("Request failed with status code 404"), {
            response: { status: 404, data: new Blob([JSON.stringify({ error: "File not found." })]) },
        });
        vi.spyOn(api, "get").mockRejectedValue(refused);

        const error = await downloadFile([{ _id: "a", isDirectory: false, name: "a.txt" }]).catch((err) => err);

        expect(getErrorMessage(error)).toBe("File not found.");
    });
});
