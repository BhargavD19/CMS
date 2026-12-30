import React from "react";
import { ArrowLeft } from "lucide-react";
import { Link } from "react-router-dom";
import SubscriptionPlans from "./SubscriptionPlans";
import { getAdminSubscriptionAccount } from "../utils/subscriptionFlow";
import { useAppBranding } from "../config/appBranding";
import BrandLogo from "../components/BrandLogo";
import "./LandingPage.css";
export default function PlansPage(){
 const { appName, branding } = useAppBranding();
 const account = getAdminSubscriptionAccount();
 return <main className="subscription-page"><header className="subscription-page-nav"><Link to="/" className="subscription-page-brand"><BrandLogo size={24}/><span><b>{branding?.headerBrandName || appName}</b></span></Link><Link to={account ? "/subscription" : "/"} className="subscription-back"><ArrowLeft size={16}/> {account ? "My subscription" : "Back to home"}</Link></header>{account && <section className="landing-account-notice" aria-label="Signed-in Admin"><strong>Welcome, {account.name || account.email}</strong><p>Choose your subscription below. Your registered account details will be used automatically.</p></section>}<SubscriptionPlans/></main>
}
