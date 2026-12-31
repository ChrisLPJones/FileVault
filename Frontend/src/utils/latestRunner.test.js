import { describe, expect, it, vi } from "vitest";
import { latestRunner } from "./latestRunner";

// A task whose runs are finished by hand
const manual = () => {
    const runs = [];
    const task = vi.fn(() => new Promise((resolve, reject) => runs.push({ resolve, reject })));
    return { runs, task };
};
const settle = () => new Promise((resolve) => setTimeout(resolve));

describe("latestRunner", () => {
    it("runs one at a time, and calls made meanwhile share one run that starts after them", async () => {
        const { runs, task } = manual();
        const reload = latestRunner(task);
        const first = reload();
        const later = [reload(), reload(), reload()];
        await settle();
        expect(task).toHaveBeenCalledTimes(1);

        runs[0].resolve("old");
        await expect(first).resolves.toBe("old");
        await settle();
        expect(task).toHaveBeenCalledTimes(2);
        runs[1].resolve("new");
        await expect(Promise.all(later)).resolves.toEqual(["new", "new", "new"]);
    });

    it("gives a call made during the second run a third", async () => {
        const { runs, task } = manual();
        const reload = latestRunner(task);
        reload();
        reload();
        runs[0].resolve();
        await settle();
        const third = reload();
        await settle();
        expect(task).toHaveBeenCalledTimes(2);

        runs[1].resolve();
        await settle();
        expect(task).toHaveBeenCalledTimes(3);
        runs[2].resolve("latest");
        await expect(third).resolves.toBe("latest");
    });

    it("never overlaps, also when called as soon as a run finishes", async () => {
        const { runs, task } = manual();
        const reload = latestRunner(task);
        const first = reload();
        const fromContinuation = first.then(() => reload());
        reload();

        runs[0].resolve();
        await settle();
        expect(task).toHaveBeenCalledTimes(2);
        runs[1].resolve();
        await settle();
        runs[2]?.resolve();
        await fromContinuation;
    });

    it("carries on after a failed run", async () => {
        const { runs, task } = manual();
        const reload = latestRunner(task);
        const failing = reload();
        const waiting = reload();

        runs[0].reject(new Error("429"));
        await expect(failing).rejects.toThrow("429");
        await settle();
        runs[1].resolve("ok");
        await expect(waiting).resolves.toBe("ok");
        const after = reload();
        await settle();
        runs[2].resolve("again");
        await expect(after).resolves.toBe("again");
    });
});
