import React, { useEffect, useState } from "react";
import { ChevronRight, Menu, X } from "lucide-react";
import { Link, useLocation } from "react-router-dom";
import { useAppBranding } from "../config/appBranding";
import BrandLogo from "./BrandLogo";

const PUBLIC_NAV_ITEMS = [
  { label: "Home", to: "/" },
  { label: "Features", to: "/features" },
  { label: "Pricing", to: "/plans" },
  { label: "Reports", to: "/reports" },
  { label: "Contact", to: "/contact" },
];

const normalizePath = (value = "/") => {
  const cleaned = String(value || "/").trim().toLowerCase().replace(/\/+$/, "");
  return cleaned || "/";
};

const isNavItemActive = (itemTo, currentPath) => {
  const path = normalizePath(currentPath);
  if (itemTo === "/") return path === "/";
  if (itemTo === "/plans") {
    return path === "/plans" || path === "/pricing" || path.startsWith("/subscribe/");
  }
  return path === normalizePath(itemTo);
};

export default function PublicNavbar({ onNavigateAway } = {}) {
  const { pathname } = useLocation();
  const { appName, branding } = useAppBranding();
  const [mobileOpen, setMobileOpen] = useState(false);

  useEffect(() => {
    setMobileOpen(false);
  }, [pathname]);

  useEffect(() => {
    if (!mobileOpen || typeof window === "undefined") return undefined;
    const handleKeyDown = (event) => {
      if (event.key === "Escape") {
        setMobileOpen(false);
      }
    };
    window.addEventListener("keydown", handleKeyDown);
    return () => window.removeEventListener("keydown", handleKeyDown);
  }, [mobileOpen]);

  const handleLinkClick = (targetPath) => (event) => {
    if (typeof onNavigateAway === "function") {
      onNavigateAway(event, targetPath);
    }
    if (!event.defaultPrevented) {
      setMobileOpen(false);
    }
  };

  return (
    <header className="landing-nav landing-nav--sticky" aria-label="Primary Navigation">
      <div className="landing-nav-inner">
        <Link className="landing-brand" to="/" onClick={handleLinkClick("/")}>
          <span className="landing-brand-mark">
            <BrandLogo size={24} strokeWidth={2.5} />
          </span>
          <span className="landing-brand-text">
            <strong>{branding?.headerBrandName || appName}</strong>
            {branding?.headerTagline ? (
              <small>{branding.headerTagline}</small>
            ) : null}
          </span>
        </Link>

        <div className="landing-nav-center">
          <nav className="landing-primary-links" aria-label="Main navigation">
            {PUBLIC_NAV_ITEMS.map((item) => {
              const active = isNavItemActive(item.to, pathname);
              return (
                <Link
                  key={item.to}
                  to={item.to}
                  className={active ? "is-active" : undefined}
                  aria-current={active ? "page" : undefined}
                  onClick={handleLinkClick(item.to)}
                >
                  {item.label}
                </Link>
              );
            })}
          </nav>
        </div>

        <div className="landing-nav-actions">
          <Link
            to="/register/clinic-owner"
            className="landing-nav-link"
            onClick={handleLinkClick("/register/clinic-owner")}
          >
            Register
          </Link>
          <div className="landing-staff-actions">
            <Link
              to="/login"
              className="landing-nav-signin"
              onClick={handleLinkClick("/login")}
            >
              Sign In
            </Link>
            <Link
              to="/plans"
              className="landing-nav-button"
              onClick={handleLinkClick("/plans")}
            >
              <span>Get Started</span>
              <ChevronRight size={16} aria-hidden="true" />
            </Link>
          </div>
          <button
            type="button"
            className="landing-mobile-toggle"
            aria-expanded={mobileOpen}
            aria-controls="public-mobile-nav"
            aria-label={mobileOpen ? "Close navigation menu" : "Open navigation menu"}
            onClick={() => setMobileOpen((current) => !current)}
          >
            {mobileOpen ? <X size={20} aria-hidden="true" /> : <Menu size={20} aria-hidden="true" />}
          </button>
        </div>
      </div>

      {mobileOpen ? (
        <nav
          id="public-mobile-nav"
          className="landing-mobile-drawer"
          aria-label="Mobile navigation"
        >
          <div className="landing-mobile-links">
            {PUBLIC_NAV_ITEMS.map((item) => {
              const active = isNavItemActive(item.to, pathname);
              return (
                <Link
                  key={item.to}
                  to={item.to}
                  className={active ? "is-active" : undefined}
                  aria-current={active ? "page" : undefined}
                  onClick={handleLinkClick(item.to)}
                >
                  {item.label}
                </Link>
              );
            })}
          </div>
          <div className="landing-mobile-actions">
            <Link
              to="/register/clinic-owner"
              className="landing-nav-link"
              onClick={handleLinkClick("/register/clinic-owner")}
            >
              Register
            </Link>
            <Link
              to="/login"
              className="landing-nav-signin"
              onClick={handleLinkClick("/login")}
            >
              Sign In
            </Link>
            <Link
              to="/plans"
              className="landing-nav-button"
              onClick={handleLinkClick("/plans")}
            >
              <span>Get Started</span>
              <ChevronRight size={16} aria-hidden="true" />
            </Link>
          </div>
        </nav>
      ) : null}
    </header>
  );
}
