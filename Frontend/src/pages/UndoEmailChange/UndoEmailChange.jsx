import { useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { getErrorMessage } from "../../api/api";
import { undoEmailChangeByLinkAPI } from "../../api/accountEmailAPI";
import { endSession } from "../../utils/auth";
import "../Auth/Auth.css";

// Opened from the "your email address was changed" notice sent to the old address
// (/undo-email-change?token=...). Works without logging in. It changes the account and signs out
// every device, so it waits for a click instead of acting on load (an email scanner or prefetch
// would fire it).
function UndoEmailChange() {
    const [params] = useSearchParams();
    const token = params.get("token") ?? "";
    const [submitting, setSubmitting] = useState(false);
    const [result, setResult] = useState(null);

    const handleUndo = async () => {
        setSubmitting(true);
        try {
            const data = await undoEmailChangeByLinkAPI(token);
            // Every session was signed out, including any in this browser
            endSession();
            setResult({ ok: true, message: data.success });
        } catch (err) {
            setResult({ ok: false, message: getErrorMessage(err, "Could not undo the email change") });
        }
        setSubmitting(false);
    };

    return (
        <div className="auth-page">
            <div className="auth-card">
                <h1 className="auth-title">Undo email change</h1>
                {!token && (
                    <div className="auth-alert auth-alert-top danger" role="alert">This link is incomplete. Open the link from the email again.</div>
                )}
                {token && !result && (
                    <>
                        <p className="auth-subtitle">
                            The email address of your FileVault account was changed. If that wasn&apos;t you, undo it here.
                            This puts the old address back, signs you out of every device and sends a link to set a new
                            password to the old address.
                        </p>
                        <button type="button" className="auth-button" disabled={submitting} onClick={handleUndo}>
                            {submitting ? "Undoing…" : "Undo the change and sign out everywhere"}
                        </button>
                    </>
                )}
                {result && (
                    <>
                        <div className={`auth-alert auth-alert-top ${result.ok ? "success" : "danger"}`} role={result.ok ? "status" : "alert"}>
                            {result.message}
                        </div>
                        <Link to="/login" className="auth-button auth-button-link">Log in</Link>
                    </>
                )}
            </div>
        </div>
    );
}

export default UndoEmailChange;
