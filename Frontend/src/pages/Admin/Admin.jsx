import { useCallback, useEffect, useRef, useState } from "react";
import { getErrorMessage } from "../../api/api";
import {
    createUserAPI,
    deleteUserAPI,
    getAdminStatsAPI,
    getAdminUsersAPI,
    setUserPasswordAPI,
    setUserPermanentAPI,
    setUserQuotaAPI,
    setUserSuspendedAPI,
} from "../../api/adminAPI";
import { formatBytes } from "../../utils/formatBytes";
import { DeleteAccountDialog, SetPasswordDialog } from "./AccountDialogs";
import CreateAccountForm from "./CreateAccountForm";
import { UNITS } from "./quotaUnits";
import UserAvatar from "./UserAvatar";
import "./Admin.css";

const formatWhen = (value) =>
    value ? new Date(value).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }) : "Never";

// "City, Region, Country" with any missing part left out; "Unknown" when there is nothing
const formatLocation = (user) =>
    [user.lastLoginCity, user.lastLoginRegion, user.lastLoginCountry].filter(Boolean).join(", ") || "Unknown";

// A quota in the biggest unit that gives a whole-ish number, for the edit box
const toEditable = (bytes) => {
    const unit = bytes >= UNITS.TB && bytes % UNITS.TB === 0 ? "TB" : bytes >= UNITS.GB ? "GB" : "MB";
    return { amount: String(Math.round((bytes / UNITS[unit]) * 100) / 100), unit };
};

// One user's quota: shown as text, with Change to edit it and "Use default" to clear the override
function QuotaCell({ user, onSave }) {
    const [editing, setEditing] = useState(null); // { amount, unit } while editing
    const [saving, setSaving] = useState(false);
    const [error, setError] = useState(null);

    const save = async (quotaBytes) => {
        setSaving(true);
        setError(null);
        try {
            await onSave(user, quotaBytes);
            setEditing(null);
        } catch (err) {
            setError(getErrorMessage(err, "Could not change the quota"));
        } finally {
            setSaving(false);
        }
    };

    if (!editing) {
        return (
            <div className="admin-quota">
                <span>
                    {formatBytes(user.quota)}
                    {user.quotaOverride === null && <span className="admin-muted"> (default)</span>}
                </span>
                <button
                    type="button"
                    className="admin-link-button"
                    aria-label={`Change quota for ${user.email}`}
                    onClick={() => setEditing(toEditable(user.quota))}
                >
                    Change
                </button>
            </div>
        );
    }

    const amount = Number(editing.amount);
    const valid = editing.amount.trim() !== "" && Number.isFinite(amount) && amount >= 0;

    return (
        <form
            className="admin-quota-form"
            onSubmit={(event) => {
                event.preventDefault();
                if (valid) save(Math.round(amount * UNITS[editing.unit]));
            }}
        >
            <input
                type="number"
                min="0"
                step="any"
                aria-label={`Quota for ${user.email}`}
                value={editing.amount}
                onChange={(event) => setEditing({ ...editing, amount: event.target.value })}
                autoFocus
            />
            <select
                aria-label="Unit"
                value={editing.unit}
                onChange={(event) => setEditing({ ...editing, unit: event.target.value })}
            >
                {Object.keys(UNITS).map((unit) => <option key={unit}>{unit}</option>)}
            </select>
            <button type="submit" className="admin-button" disabled={!valid || saving}>Save</button>
            {user.quotaOverride !== null && (
                <button type="button" className="admin-button secondary" disabled={saving} onClick={() => save(null)}>
                    Use default
                </button>
            )}
            <button type="button" className="admin-button secondary" disabled={saving} onClick={() => setEditing(null)}>
                Cancel
            </button>
            {error && <div className="admin-error" role="alert">{error}</div>}
        </form>
    );
}

// The "Actions" button of a row and the choices it opens: set password, permanent, suspend, delete.
// Administrators have no such menu (it is only rendered for other accounts). A click outside the
// open menu, or Escape, closes it.
function RowActions({ user, open, onOpenChange, onChoose }) {
    const setOpen = (value) => onOpenChange(value ? user.id : null);
    const name = `${user.firstName} ${user.lastName}`.trim();
    const container = useRef(null);

    useEffect(() => {
        if (!open) return undefined;
        const onPointerDown = (event) => {
            if (!container.current?.contains(event.target)) onOpenChange(null);
        };
        const onKeyDown = (event) => {
            if (event.key === "Escape") onOpenChange(null);
        };
        document.addEventListener("mousedown", onPointerDown);
        document.addEventListener("keydown", onKeyDown);
        return () => {
            document.removeEventListener("mousedown", onPointerDown);
            document.removeEventListener("keydown", onKeyDown);
        };
    }, [open, onOpenChange]);

    const choose = (action) => {
        setOpen(false);
        onChoose(action, user);
    };

    return (
        <div className="admin-actions" ref={container}>
            <button
                type="button"
                className="admin-link-button"
                aria-haspopup="menu"
                aria-expanded={open}
                aria-label={`Actions for ${user.email}`}
                onClick={() => setOpen(!open)}
            >
                Actions
            </button>
            {open && (
                <div className="admin-menu" role="menu" aria-label={`Actions for ${name || user.email}`}>
                    <button type="button" role="menuitem" onClick={() => choose("password")}>Set password</button>
                    <button type="button" role="menuitem" onClick={() => choose("permanent")}>
                        {user.isPermanent ? "Remove permanent" : "Make permanent"}
                    </button>
                    <button type="button" role="menuitem" onClick={() => choose("suspend")}>
                        {user.suspendedAt ? "Unsuspend account" : "Suspend account"}
                    </button>
                    <button type="button" role="menuitem" className="danger" onClick={() => choose("delete")}>
                        Delete account
                    </button>
                </div>
            )}
        </div>
    );
}

// For the server owner: every account with its usage and quota, and totals for the server.
// The API only answers administrators (checked on every request).
export default function Admin() {
    const [data, setData] = useState(null); // { users, stats }
    const [error, setError] = useState(null);
    const [version, setVersion] = useState(0); // bumped to reload
    const [dialog, setDialog] = useState(null); // { type: "password" | "delete", user }
    const [openMenuId, setOpenMenuId] = useState(null); // the one row whose Actions menu is open
    const openerLabel = useRef(null); // Actions button that opened the current dialog
    const [creating, setCreating] = useState(false);
    const [notice, setNotice] = useState(null); // what the last action did
    const [actionError, setActionError] = useState(null); // why the last row action failed

    useEffect(() => {
        let cancelled = false;
        Promise.all([getAdminUsersAPI(), getAdminStatsAPI()])
            .then(([users, stats]) => {
                if (cancelled) return;
                setData({ users, stats });
                setError(null);
            })
            .catch((err) => {
                if (cancelled) return;
                setError(err?.response?.status === 403
                    ? "Only administrators can see this page."
                    : getErrorMessage(err, "Could not load the admin page"));
            });
        return () => {
            cancelled = true;
        };
    }, [version]);

    const saveQuota = useCallback(async (user, quotaBytes) => {
        await setUserQuotaAPI(user.id, quotaBytes);
        setVersion((v) => v + 1);
    }, []);

    const reload = () => setVersion((v) => v + 1);

    // Close the dialog and give focus back to the Actions button that opened it
    const closeDialog = () => {
        setDialog(null);
        const label = openerLabel.current;
        if (!label) return;
        setTimeout(() => {
            const buttons = document.querySelectorAll("button[aria-haspopup='menu']");
            Array.from(buttons).find((b) => b.getAttribute("aria-label") === label)?.focus();
        }, 0);
    };

    const chooseAction = async (action, user) => {
        openerLabel.current = `Actions for ${user.email}`;
        setNotice(null);
        setActionError(null);
        if (action === "suspend") {
            const suspend = !user.suspendedAt;
            try {
                await setUserSuspendedAPI(user.id, suspend);
                setNotice(suspend
                    ? `${user.email} is suspended and signed out everywhere. Their files are kept.`
                    : `${user.email} is no longer suspended.`);
                reload();
            } catch (err) {
                setActionError(getErrorMessage(err, suspend ? "Could not suspend the account" : "Could not unsuspend the account"));
            }
            return;
        }
        if (action !== "permanent") {
            setDialog({ type: action, user });
            return;
        }
        try {
            await setUserPermanentAPI(user.id, !user.isPermanent);
            setNotice(`${user.email} is ${user.isPermanent ? "no longer" : "now"} a permanent account.`);
            reload();
        } catch (err) {
            setActionError(getErrorMessage(err, "Could not change the permanent setting"));
        }
    };

    // These throw on failure; their dialog shows the message
    const savePassword = async (user, password) => {
        await setUserPasswordAPI(user.id, password);
        closeDialog();
        setNotice(`Password set for ${user.email}. They have been signed out everywhere.`);
    };

    const deleteAccount = async (user) => {
        await deleteUserAPI(user.id);
        closeDialog();
        setNotice(`The account for ${user.email} was deleted.`);
        reload();
    };

    const createAccount = async (details) => {
        await createUserAPI(details);
        setCreating(false);
        setActionError(null);
        setNotice(`Account created for ${details.email}. They can sign in now.`);
        reload();
    };

    if (error && !data) {
        return (
            <div className="admin-page">
                <h1 className="admin-title">Admin</h1>
                <div className="admin-card admin-error" role="alert">{error}</div>
            </div>
        );
    }

    if (!data) return <div className="admin-page"><p className="admin-loading">Loading…</p></div>;

    const { users, stats } = data;
    const hosted = stats.mode === "hosted";
    const diskUsed = stats.diskTotalBytes != null && stats.diskFreeBytes != null ? stats.diskTotalBytes - stats.diskFreeBytes : null;
    const onDisk = stats.storageBytesOnDisk != null ? `${formatBytes(stats.storageBytesOnDisk)} on disk, encrypted` : "Size of all files";
    const tiles = [
        ["Users", stats.userCount, `${stats.adminCount} admin${stats.adminCount === 1 ? "" : "s"}${stats.suspendedCount ? `, ${stats.suspendedCount} suspended` : ""}`],
        ["Files", stats.fileCount.toLocaleString(), `${stats.folderCount.toLocaleString()} folders`],
        ["Stored", formatBytes(stats.totalStoredBytes), stats.diskIncomplete ? `${onDisk}. Some folders couldn't be read.` : onDisk],
        ["Disk", diskUsed != null ? `${formatBytes(stats.diskFreeBytes)} free` : "Unknown",
            diskUsed != null ? `${formatBytes(diskUsed)} of ${formatBytes(stats.diskTotalBytes)} used` : "Couldn't read the disk",
            // The tile turns to a warning when uploads are being refused
            stats.diskUploadsPaused === true],
    ];

    return (
        <div className="admin-page">
            <h1 className="admin-title">Admin</h1>

            <section className="admin-stats" aria-label="Server totals">
                {tiles.map(([label, value, detail, warning]) => (
                    <div key={label} className={`admin-card admin-stat${warning ? " admin-stat-warning" : ""}`}>
                        <div className="admin-stat-label">{label}</div>
                        <div className="admin-stat-value">{value}</div>
                        <div className="admin-muted">{detail}</div>
                    </div>
                ))}
            </section>

            {/* Uploads are refused past this. Outside the tiles, so the Disk tile doesn't stretch its row */}
            {stats.maxDiskUsePercent != null && (
                <p className={stats.diskUploadsPaused ? "admin-disk-limit admin-error" : "admin-disk-limit"}>
                    Uploads stop when the disk is {stats.maxDiskUsePercent}% full.{stats.diskUploadsPaused && " Uploads are paused."}
                </p>
            )}

            <section className="admin-card" aria-labelledby="admin-users-heading">
                <div className="admin-users-header">
                    <h2 id="admin-users-heading">Users</h2>
                    {!creating && (
                        <button type="button" className="admin-button" onClick={() => { setNotice(null); setCreating(true); }}>
                            Create account
                        </button>
                    )}
                </div>
                <p className="admin-muted">
                    New accounts get {formatBytes(stats.defaultQuotaBytes)} unless you change their quota.
                    {stats.permanentQuotaBytes != null &&
                        ` Permanent accounts and admins get ${formatBytes(stats.permanentQuotaBytes)}.`}
                </p>
                {creating && <CreateAccountForm onCreate={createAccount} onCancel={() => setCreating(false)} />}
                {notice && <div className="admin-notice" role="status">{notice}</div>}
                {actionError && <div className="admin-error" role="alert">{actionError}</div>}
                {error && <div className="admin-error" role="alert">{error}</div>}
                <div className="admin-table-scroll">
                    <table className="admin-table">
                        <thead>
                            <tr>
                                <th scope="col">Name</th>
                                <th scope="col">Created</th>
                                <th scope="col">Last login</th>
                                <th scope="col">Login location</th>
                                {hosted && <th scope="col">Last active</th>}
                                {hosted && <th scope="col">Removal due</th>}
                                <th scope="col" className="numeric">Files</th>
                                <th scope="col">Storage used</th>
                                <th scope="col">Quota</th>
                            </tr>
                        </thead>
                        <tbody>
                            {users.map((user) => {
                                const percent = user.quota > 0 ? Math.min(100, (user.bytesUsed / user.quota) * 100) : 100;
                                return (
                                    <tr key={user.id}>
                                        <td>
                                            <div className="admin-person">
                                                <UserAvatar
                                                    userId={user.id}
                                                    name={`${user.firstName} ${user.lastName}`.trim() || user.email}
                                                    version={user.avatarUpdatedAt}
                                                />
                                                <div className="admin-person-text">
                                                    <div className="admin-name">
                                                        {`${user.firstName} ${user.lastName}`.trim()}
                                                        {user.isAdmin && <span className="admin-badge">Admin</span>}
                                                        {user.isPermanent && <span className="admin-badge permanent">Permanent</span>}
                                                        {user.suspendedAt && <span className="admin-badge suspended">Suspended</span>}
                                                    </div>
                                                    <div className="admin-muted admin-email">{user.email}</div>
                                                    {user.pendingEmail && (
                                                        <div className="admin-muted admin-email" title={`Link expires ${formatWhen(user.pendingEmailExpiresAt)}`}>
                                                            Waiting to confirm: {user.pendingEmail}
                                                        </div>
                                                    )}
                                                    {!user.isAdmin && (
                                                        <RowActions
                                                            user={user}
                                                            open={openMenuId === user.id}
                                                            onOpenChange={setOpenMenuId}
                                                            onChoose={chooseAction}
                                                        />
                                                    )}
                                                </div>
                                            </div>
                                        </td>
                                        <td>{formatWhen(user.createdAt)}</td>
                                        <td>{formatWhen(user.lastLogin)}</td>
                                        <td>
                                            {user.lastLoginIp ? (
                                                <div className="admin-location">
                                                    <div>{user.lastLoginIp}</div>
                                                    <div className="admin-muted">{formatLocation(user)}</div>
                                                </div>
                                            ) : (
                                                <span className="admin-muted">Unknown</span>
                                            )}
                                        </td>
                                        {hosted && <td>{formatWhen(user.lastActiveAt)}</td>}
                                        {hosted && (
                                            <td>
                                                {user.removalDueAt
                                                    ? formatWhen(user.removalDueAt)
                                                    : <span className="admin-muted">Not removed</span>}
                                            </td>
                                        )}
                                        <td className="numeric">{user.fileCount.toLocaleString()}</td>
                                        <td>
                                            <div>{formatBytes(user.bytesUsed)}</div>
                                            <div
                                                className={`admin-usage ${percent >= 90 ? "full" : ""}`}
                                                role="progressbar"
                                                aria-label={`Storage used by ${user.email}`}
                                                aria-valuenow={Math.round(percent)}
                                                aria-valuemin={0}
                                                aria-valuemax={100}
                                            >
                                                <div style={{ width: `${percent}%` }} />
                                            </div>
                                        </td>
                                        <td><QuotaCell user={user} onSave={saveQuota} /></td>
                                    </tr>
                                );
                            })}
                        </tbody>
                    </table>
                </div>
                {users.some((user) => user.lastLoginGeoFromDbIp) && (
                    <p className="admin-muted">
                        <a href="https://db-ip.com" target="_blank" rel="noopener noreferrer">IP geolocation by DB-IP</a>
                    </p>
                )}
            </section>

            {dialog?.type === "password" && (
                <SetPasswordDialog user={dialog.user} onSave={savePassword} onClose={closeDialog} />
            )}
            {dialog?.type === "delete" && (
                <DeleteAccountDialog user={dialog.user} onDelete={deleteAccount} onClose={closeDialog} />
            )}
        </div>
    );
}
