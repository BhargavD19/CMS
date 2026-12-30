import React from "react";
import { Link } from "react-router-dom";
import { ArrowLeft } from "lucide-react";
import { useAppBranding } from "../config/appBranding";
import BrandLogo from "../components/BrandLogo";
import "../Landing/LandingPage.css";
import "./LegalPage.css";

function LegalLayout({ documentKey }) {
  const { appName, branding } = useAppBranding();
  const isPrivacy = documentKey === "privacy";

  return (
    <div className="legal-page">
      <header className="landing-nav">
        <Link to="/" className="landing-brand">
          <BrandLogo size={20} strokeWidth={2.5} />
          <strong>{branding?.headerBrandName || appName}</strong>
        </Link>

        <div className="landing-nav-center">
          <Link to="/" className="landing-nav-link">Home</Link>
          <Link to="/plans" className="landing-nav-link">Plans</Link>
          <Link to="/terms-and-conditions" className="landing-nav-link">Terms</Link>
          <Link to="/privacy-policy" className="landing-nav-link">Privacy</Link>
        </div>

        <div className="landing-nav-actions">
          <Link to="/login" className="landing-nav-button">
            Sign In
          </Link>
        </div>
      </header>

      <main className="legal-shell">
        <article className="legal-card">
          <span className="legal-badge">
            {isPrivacy ? `${appName} Privacy Notice` : `${appName} Service Terms`}
          </span>
          <h1>{isPrivacy ? "Privacy Policy" : "Terms & Conditions"}</h1>
          <p className="legal-updated">
            Platform: {appName}
          </p>

          {isPrivacy ? (
            <>
              <section className="legal-section">
                <h2>1. Information Handled by {appName}</h2>
                <p>
                  {appName} processes clinic operations, patient registration, appointment scheduling,
                  clinical records, prescriptions, laboratory reports, pharmacy inventory, and payment
                  transaction records on behalf of participating healthcare organizations.
                </p>
              </section>

              <section className="legal-section">
                <h2>2. How Data Is Used</h2>
                <ul>
                  <li>Delivering authorized portal access for patients, doctors, clinic staff, and administrators.</li>
                  <li>Sending transactional alerts such as OTP verification codes, credentials, appointments, and billing confirmations.</li>
                  <li>Reconciling hospital and platform subscription payments with configured payment gateways.</li>
                </ul>
              </section>

              <section className="legal-section">
                <h2>3. Access Control &amp; Security</h2>
                <p>
                  Access to healthcare data inside {appName} is governed by role-based permissions,
                  authenticated sessions, and clinic-level data isolation configured by authorized administrators.
                </p>
              </section>

              <section className="legal-section">
                <h2>4. Data Governance &amp; Inquiries</h2>
                <p>
                  Patients and clinic personnel should contact their registered clinic administrator regarding
                  clinical records, billing statements, or account updates within {appName}.
                </p>
              </section>
            </>
          ) : (
            <>
              <section className="legal-section">
                <h2>1. Scope of Service</h2>
                <p>
                  These Terms &amp; Conditions govern access to the {appName} platform, including administrative,
                  clinical, diagnostic, pharmacy, and patient portals operated for participating clinics and hospitals.
                </p>
              </section>

              <section className="legal-section">
                <h2>2. Authorized Accounts &amp; Responsibilities</h2>
                <ul>
                  <li>Users must keep login credentials, temporary passwords, and one-time verification codes confidential.</li>
                  <li>Clinics and administrators are responsible for maintaining accurate staff roles and facility details.</li>
                  <li>Unauthorized access attempts, automated scraping, or misuse of patient records is prohibited.</li>
                </ul>
              </section>

              <section className="legal-section">
                <h2>3. Subscriptions &amp; Online Payments</h2>
                <p>
                  Clinic subscription plans and hospital billing transactions are processed according to the active
                  plan terms and verified gateway webhooks configured for {appName}.
                </p>
              </section>

              <section className="legal-section">
                <h2>4. Availability &amp; Support</h2>
                <p>
                  {appName} is provided to support clinic workflow and care coordination. Participating organizations
                  remain responsible for clinical judgment and compliance with applicable healthcare regulations.
                </p>
              </section>
            </>
          )}

          <div className="legal-actions">
            <Link to="/login" className="landing-nav-link" style={{ display: "inline-flex", alignItems: "center", gap: 6 }}>
              <ArrowLeft size={16} /> Back to Sign In
            </Link>

            <div className="legal-action-links">
              {isPrivacy ? (
                <Link to="/terms-and-conditions">View Terms &amp; Conditions</Link>
              ) : (
                <Link to="/privacy-policy">View Privacy Policy</Link>
              )}
              <Link to="/patient/login">Patient Portal</Link>
            </div>
          </div>
        </article>
      </main>

      <footer className="landing-footer">
        <div className="landing-footer-inner">
          <div className="landing-footer-brand">
            <BrandLogo size={20} />
            <strong>{appName}</strong>
          </div>
          <p className="landing-footer-note">
            Unified clinical operations, patient care coordination, and billing platform.
          </p>
          <div className="landing-footer-links">
            <Link to="/terms-and-conditions">Terms &amp; Conditions</Link>
            <Link to="/privacy-policy">Privacy Policy</Link>
            <Link to="/login">Staff Login</Link>
            <Link to="/patient/login">Patient Portal</Link>
          </div>
        </div>
      </footer>
    </div>
  );
}

export function TermsAndConditionsPage() {
  return <LegalLayout documentKey="terms" />;
}

export function PrivacyPolicyPage() {
  return <LegalLayout documentKey="privacy" />;
}

export default LegalLayout;
