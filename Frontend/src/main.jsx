import React from "react";
import ReactDOM from "react-dom/client";
import "./styles/theme.css";
import Layout from "./pages/Layout/Layout";
import Login from "./pages/Login/Login";
import Register from "./pages/Register/Register";
import Dashboard from "./pages/Dashboard/Dashboard";
import Settings from "./pages/Settings/Settings";
import Admin from "./pages/Admin/Admin";
import ErrorPage from "./pages/Error/Errorpage";
import SharePage from "./pages/Share/SharePage";
import SharedLinks from "./pages/SharedLinks/SharedLinks";
import ForgotPassword from "./pages/ForgotPassword/ForgotPassword";
import ResetPassword from "./pages/ResetPassword/ResetPassword";
import VerifyEmail from "./pages/VerifyEmail/VerifyEmail";
import ConfirmEmailChange from "./pages/ConfirmEmailChange/ConfirmEmailChange";
import CancelEmailChange from "./pages/CancelEmailChange/CancelEmailChange";
import UndoEmailChange from "./pages/UndoEmailChange/UndoEmailChange";
import Privacy from "./pages/Privacy/Privacy";
import ProtectedRoute from "./components/ProtectedRoute";
import { createBrowserRouter, RouterProvider } from "react-router-dom";
import PublicRoute from "./components/PublicRoute";


const router = createBrowserRouter([
    {
        path: "/",
        element: <Layout />,
        errorElement: <ErrorPage />,
        children: [
            {
                index: true,
                element: (
                    <PublicRoute>
                        <Login />
                    </PublicRoute>
                ),
            },
            {
                path: "login",
                element: (
                    <PublicRoute>
                        <Login />
                    </PublicRoute>
                ),
            },
            {
                path: "register",
                element: (
                    <PublicRoute>
                        <Register />
                    </PublicRoute>
                ),
            },
            {
                path: "dashboard",
                element: (
                    <ProtectedRoute>
                        <Dashboard />
                    </ProtectedRoute>
                ),
            },
            {
                path: "forgot-password",
                element: (
                    <PublicRoute>
                        <ForgotPassword />
                    </PublicRoute>
                ),
            },
            {
                // Links from emails work whether or not the visitor is logged in
                path: "reset-password",
                element: <ResetPassword />,
            },
            {
                path: "verify-email",
                element: <VerifyEmail />,
            },
            {
                // Needs a login as the account that asked, but handles that itself
                path: "confirm-email",
                element: <ConfirmEmailChange />,
            },
            {
                path: "cancel-email-change",
                element: <CancelEmailChange />,
            },
            {
                path: "undo-email-change",
                element: <UndoEmailChange />,
            },
            {
                // Hosted sites only (the page shows the not-found page on a self-hosted install)
                path: "privacy",
                element: <Privacy />,
            },
            {
                // Share links work whether or not the visitor is logged in
                path: "s/:token",
                element: <SharePage />,
            },
            {
                path: "shared-links",
                element: (
                    <ProtectedRoute>
                        <SharedLinks />
                    </ProtectedRoute>
                ),
            },
            {
                path: "settings",
                element: (
                    <ProtectedRoute>
                        <Settings />
                    </ProtectedRoute>
                ),
            },
            {
                path: "admin",
                element: (
                    <ProtectedRoute>
                        <Admin />
                    </ProtectedRoute>
                ),
            },
        ],
    },
]);

ReactDOM.createRoot(document.getElementById("root")).render(
    <React.StrictMode>
        <RouterProvider router={router} />
    </React.StrictMode>
);
