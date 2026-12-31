import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import RecycleBin from "./RecycleBin";
import { getTrashAPI, restoreTrashAPI } from "../../api/trashAPI";

vi.mock("../../api/trashAPI", () => ({
  getTrashAPI: vi.fn(),
  restoreTrashAPI: vi.fn(),
  deleteFromTrashAPI: vi.fn(),
  emptyTrashAPI: vi.fn(),
}));
vi.mock("../../contexts/RecycleBinContext", () => ({ useRecycleBin: () => ({ isBinOpen: true }) }));
vi.mock("../../contexts/SearchContext", () => ({ useSearch: () => ({ term: "" }) }));

describe("Recycle bin", () => {
  it("explains what the permanent delete buttons do, even while they are disabled", async () => {
    getTrashAPI.mockResolvedValue([]);
    render(<RecycleBin />);
    await screen.findByText(/stay here until you empty the bin/);

    const del = screen.getByRole("button", { name: /Delete permanently/ });
    const empty = screen.getByRole("button", { name: "Empty bin" });
    expect(del).toBeDisabled();
    expect(empty).toBeDisabled();
    expect(del.parentElement).toHaveAttribute("title", "Delete the selected items for good. This can't be undone.");
    expect(empty.parentElement).toHaveAttribute("title", "Delete everything in the bin for good. This can't be undone.");
  });

  it("ignores Restore while a restore is running", async () => {
    getTrashAPI.mockResolvedValue([
      { _id: "1", name: "a.txt", isDirectory: false, originalFolder: "", size: 1, deletedAt: "2026-01-01T00:00:00Z", purgeAt: "2026-01-31T00:00:00Z" },
    ]);
    restoreTrashAPI.mockReturnValue(new Promise(() => {}));
    render(<RecycleBin />);
    await userEvent.click((await screen.findAllByRole("checkbox")).at(-1));
    const restore = screen.getByRole("button", { name: /Restore/ });

    await userEvent.click(restore);
    await userEvent.click(restore);

    expect(restore).toBeDisabled();
    expect(restoreTrashAPI).toHaveBeenCalledTimes(1);
  });
});
