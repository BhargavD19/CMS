import React, { useState } from "react";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { ArrowLeft } from "lucide-react";
import AdminRegistration from "../components/payments/AdminRegistration";
import { useAppBranding } from "../config/appBranding";
import BrandLogo from "../components/BrandLogo";
import { sanitizeSubscriptionReturnPath } from "../utils/subscriptionFlow";
import "./LandingPage.css";

export default function ClinicOwnerRegistrationPage() {
  const { appName, branding } = useAppBranding();
  const location = useLocation();
  const navigate = useNavigate();
  const [hasUnsavedDraft, setHasUnsavedDraft] = useState(false);

  const searchParams = new URLSearchParams(location.search || "");
  const queryReturnTo = searchParams.get("returnTo");
  const queryPlanId = searchParams.get("planId");
  const rawCandidate =
    location.state?.from ||
    queryReturnTo ||
    (queryPlanId && /^[1-9]\d*$/.test(queryPlanId) ? `/subscribe/${queryPlanId}` : "");

  const safeReturnTo = sanitizeSubscriptionReturnPath(rawCandidate);
  const rejectedReturnRedirect = Boolean(rawCandidate && !safeReturnTo);

  const handleHomeClick = (event) => {
    if (
      hasUnsavedDraft &&
      typeof window !== "undefined" &&
      typeof window.confirm === "function" &&
      !window.confirm("You have unsaved registration details. Leaving this page will clear entered fields.")
    ) {
      event.preventDefault();
      return;
    }
    if (typeof navigate === "function") {
      event.preventDefault();
      navigate("/");
    }
  };

  return (
    <main className="landing-page clinic-owner-registration-page">
      <header className="landing-nav" aria-label="Registration navigation">
        <Link className="landing-brand" to="/" onClick={handleHomeClick}>
          <span className="landing-brand-mark"><BrandLogo size={24} strokeWidth={2.5} /></span>
          <span className="landing-brand-text"><strong>{branding?.headerBrandName || appName}</strong></span>
        </Link>
        <Link to="/" className="landing-nav-link" onClick={handleHomeClick}>
          <ArrowLeft size={16} /> Home
        </Link>
      </header>
      <section className="clinic-owner-registration-content">
        <p className="landing-live-status">ADMIN ACCOUNT</p>
        <h1>Create your account</h1>
        <p>Create and verify your Admin account, then choose a subscription plan.</p>
        {rejectedReturnRedirect ? (
          <p className="payment-field-hint" role="status">
            Unsupported redirect destination was ignored. Continuing with default plan selection.
          </p>
        ) : null}
        <AdminRegistration
          standalone
          returnTo={safeReturnTo || undefined}
          onDirtyChange={setHasUnsavedDraft}
        />
      </section>
    </main>
  );
}
