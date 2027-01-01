import React, { useEffect, useLayoutEffect, useRef, useState } from "react";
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

let lastPopStateTimestamp = 0;
let popListenerAttached = false;

const ensurePopListener = () => {
  if (popListenerAttached || typeof window === "undefined") return;
  popListenerAttached = true;
  window.addEventListener("popstate", () => {
    lastPopStateTimestamp = Date.now();
  });
};

const releaseStaleScrollLocks = () => {
  if (typeof document === "undefined") return;
  document.body?.classList?.remove("auth-page-no-scroll");
  if (document.body?.style) {
    if (document.body.style.overflow === "hidden") document.body.style.overflow = "";
    if (document.body.style.overflowY === "hidden") document.body.style.overflowY = "";
    if (document.body.style.position === "fixed") document.body.style.position = "";
  }
  if (document.documentElement?.style) {
    if (document.documentElement.style.overflow === "hidden") document.documentElement.style.overflow = "";
    if (document.documentElement.style.overflowY === "hidden") document.documentElement.style.overflowY = "";
  }
};

const safeScrollToTop = (behavior = "auto") => {
  if (typeof window === "undefined" || typeof window.scrollTo !== "function") return;
  try {
    if (behavior === "smooth") {
      window.scrollTo({ top: 0, behavior: "smooth" });
    } else {
      window.scrollTo(0, 0);
    }
  } catch {
    // Ignore environments like jsdom where window.scrollTo is not implemented.
  }
};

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
  const { pathname, hash } = useLocation();
  const { appName, branding } = useAppBranding();
  const [mobileOpen, setMobileOpen] = useState(false);
  const headerRef = useRef(null);

  ensurePopListener();

  useLayoutEffect(() => {
    releaseStaleScrollLocks();

    if (typeof window === "undefined") return;
    if (hash) {
      const targetId = decodeURIComponent(String(hash).replace(/^#/, ""));
      const targetEl = targetId ? document.getElementById(targetId) : null;
      if (targetEl && typeof targetEl.scrollIntoView === "function") {
        targetEl.scrollIntoView({ block: "start" });
        return;
      }
    }

    const isBackOrForward = Date.now() - lastPopStateTimestamp < 250;
    if (!isBackOrForward) {
      safeScrollToTop("auto");
    }
  }, [pathname, hash]);

  useEffect(() => {
    setMobileOpen(false);
  }, [pathname, hash]);

  useEffect(() => {
    if (!mobileOpen || typeof window === "undefined") return undefined;
    const handleKeyDown = (event) => {
      if (event.key === "Escape") {
        setMobileOpen(false);
      }
    };
    const handlePointerDown = (event) => {
      if (headerRef.current && !headerRef.current.contains(event.target)) {
        setMobileOpen(false);
      }
    };
    window.addEventListener("keydown", handleKeyDown);
    document.addEventListener("pointerdown", handlePointerDown);
    return () => {
      window.removeEventListener("keydown", handleKeyDown);
      document.removeEventListener("pointerdown", handlePointerDown);
    };
  }, [mobileOpen]);

  const handleLinkClick = (targetPath) => (event) => {
    if (typeof onNavigateAway === "function") {
      onNavigateAway(event, targetPath);
    }
    if (!event.defaultPrevented) {
      setMobileOpen(false);
      releaseStaleScrollLocks();
      if (normalizePath(pathname) === normalizePath(targetPath) && !hash) {
        safeScrollToTop("smooth");
      }
    }
  };

  return (
    <header ref={headerRef} className="landing-nav landing-nav--sticky" aria-label="Primary Navigation">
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
