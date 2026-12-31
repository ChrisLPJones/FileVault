// Runs an async task (reloading a list) one at a time, with at most one more waiting. Every call
// gets a run that starts after the call, so what it resolves to is never older than the caller's
// own change; calls made while one is running share the next. A failed run doesn't stop later ones.
export const latestRunner = (task) => {
    let running = null;
    let next = null;

    const run = () => {
        const current = (async () => task())();
        running = current;
        const done = () => {
            if (running === current) running = null;
        };
        current.then(done, done);
        return current;
    };

    return () => {
        if (next) return next;
        if (!running) return run();
        const start = () => {
            next = null;
            return run();
        };
        next = running.then(start, start);
        return next;
    };
};
