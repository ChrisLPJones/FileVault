import { describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen } from "@testing-library/react";
import { useDetectOutsideClick } from "./useDetectOutsideClick";

function Box({ onOutside }) {
    const { ref } = useDetectOutsideClick(onOutside);
    return (
        <>
            <div ref={ref}><button type="button">inside</button></div>
            <button type="button">outside</button>
        </>
    );
}

describe("useDetectOutsideClick", () => {
    it("calls the handler from the latest render for a click outside", () => {
        const first = vi.fn();
        const latest = vi.fn();
        const { rerender } = render(<Box onOutside={first} />);
        rerender(<Box onOutside={latest} />);

        fireEvent.click(screen.getByRole("button", { name: "outside" }));

        expect(latest).toHaveBeenCalledTimes(1);
        expect(first).not.toHaveBeenCalled();
    });

    it("ignores clicks inside", () => {
        const onOutside = vi.fn();
        render(<Box onOutside={onOutside} />);
        const inside = screen.getByRole("button", { name: "inside" });

        fireEvent.mouseDown(inside);
        fireEvent.click(inside);

        expect(onOutside).not.toHaveBeenCalled();
    });
});
