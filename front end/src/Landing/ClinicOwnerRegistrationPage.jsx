import React, { useState } from "react";
import { useLocation } from "react-router-dom";
import AdminRegistration from "../components/payments/AdminRegistration";
import PublicNavbar from "../components/PublicNavbar";
import { sanitizeSubscriptionReturnPath } from "../utils/subscriptionFlow";
import "./LandingPage.css";

export default function ClinicOwnerRegistrationPage() {
  const location = useLocation();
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

  const handleNavigateAway = (event) => {
    if (
      hasUnsavedDraft &&
      typeof window !== "undefined" &&
      typeof window.confirm === "function" &&
      !window.confirm("You have unsaved registration details. Leaving this page will clear entered fields.")
    ) {
      event.preventDefault();
    }
  };

  return (
    <main className="landing-page clinic-owner-registration-page">
      <PublicNavbar onNavigateAway={handleNavigateAway} />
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
