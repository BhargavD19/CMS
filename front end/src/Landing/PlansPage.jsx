import React from "react";
import { ArrowRight } from "lucide-react";
import { Link } from "react-router-dom";
import PublicNavbar from "../components/PublicNavbar";
import SubscriptionPlans from "./SubscriptionPlans";
import { getAdminSubscriptionAccount } from "../utils/subscriptionFlow";
import "./LandingPage.css";

export default function PlansPage() {
  const account = getAdminSubscriptionAccount();

  return (
    <main className="subscription-page">
      <PublicNavbar />
      {account ? (
        <section className="landing-account-notice" aria-label="Signed-in Admin">
          <div>
            <strong>Welcome, {account.name || account.email}</strong>
            <p>
              Choose your subscription below. Your registered account details will be used automatically.
            </p>
          </div>
          <Link to="/subscription" className="subscription-back">
            <span>My subscription</span>
            <ArrowRight size={15} aria-hidden="true" />
          </Link>
        </section>
      ) : null}
      <SubscriptionPlans />
    </main>
  );
}
