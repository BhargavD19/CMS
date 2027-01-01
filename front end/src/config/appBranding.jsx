import React, { createContext, useContext, useEffect, useMemo, useState } from "react";
import { apiUrl, assetUrl } from "./api";

export const DEFAULT_APP_NAME = "Pulseleef";

export const DEFAULT_BRANDING_TEMPLATES = Object.freeze({
  appName: DEFAULT_APP_NAME,
  appFullName: "{{appName}} Care Management System",
  appTagline: "Care Management System",
  browserTitle: "{{appName}}",
  logoUrl: "",
  faviconUrl: "",
  footerBrandName: "{{appName}} Care Management System",
  copyrightText: "© {{year}} {{appName}}. All rights reserved.",

  headerBrandName: "{{appName}}",
  headerTagline: "",
  heroBadgeText: "CONNECTED CARE OPERATIONS",
  heroHeading: "One Workspace, From Booking to Billing.",
  heroDescription:
    "Bring administration, reception, doctors, nurses, laboratory staff, pharmacists, and patients together throughout every visit.",
  staffPortalButtonText: "Access Staff Portal",
  patientRegisterButtonText: "Register New Patient",
  dashboardPreviewBrandName: "{{appName}}",
  featuresSectionHeading: "Keep Operations in View",
  featuresSectionDescription:
    "Administrators manage branches and staff, review patient appointments, and use billing and revenue reports to follow daily operations.",
  modulesSectionHeading: "A Workspace for Each Role",
  modulesSectionDescription:
    "Follow the work handled by each role. Available screens and actions depend on account permissions and setup.",
  rolesSectionHeading: "Dedicated Role Portals",
  rolesSectionDescription:
    "Role-based workflows for doctors, receptionists, nurses, lab technicians, pharmacists, and administrators on {{appName}}.",
  footerHeading: "Appointments | Consultations | Lab | Pharmacy | Billing",
  footerDescription: "Connected clinical operations powered by {{appName}}.",

  loginHeading: "{{appName}} Login",
  loginWelcomeMessage: "Welcome back to {{appName}}",
  loginButtonText: "Login",
  loginRegistrationButtonText: "Create Account",
  loginSecurityMessage: "Your data is secure with us",
  loginFooterText: "Version 1.0.0",

  registerHeading: "Patient Registration",
  registerWelcomeMessage: "Register with {{appName}} to book appointments and access your records.",
  forgotPasswordHeading: "Forgot Password",
  resetPasswordHeading: "Reset Password",
  patientPortalBranding: "{{appName}} Patient Portal",
  dashboardBranding: "{{appName}}",
});

const LEGACY_DEFAULT_APP_NAMES = new Set([
  "cms",
  "cms platform",
  "clinic management system",
  "cms care management system",
]);

const OPTIONAL_TEXT_FIELDS = new Set([
  "appTagline",
  "headerTagline",
  "logoUrl",
  "faviconUrl",
  "copyrightText",
  "heroBadgeText",
  "loginRegistrationButtonText",
  "loginSecurityMessage",
  "loginFooterText",
  "registerWelcomeMessage",
]);

const TEMPLATE_KEYS = Object.keys(DEFAULT_BRANDING_TEMPLATES);

export function normalizeAppBrandingName(value) {
  const trimmed = String(value ?? "").trim();
  if (!trimmed) return DEFAULT_APP_NAME;
  if (LEGACY_DEFAULT_APP_NAMES.has(trimmed.toLowerCase())) {
    return DEFAULT_APP_NAME;
  }
  return trimmed;
}

export function resolveBrandingPlaceholders(value, appName = DEFAULT_APP_NAME) {
  if (value == null) return "";
  const resolvedBrand = normalizeAppBrandingName(appName);
  const currentYear = String(new Date().getFullYear());
  return String(value)
    .replace(/\{\{\s*appName\s*\}\}/gi, resolvedBrand)
    .replace(/\{\{\s*year\s*\}\}/gi, currentYear);
}

export function buildBrandingState(rawInput = {}, previousRaw = null) {
  const source = rawInput && typeof rawInput === "object" ? rawInput : {};
  const resolvedSource =
    source.resolved && typeof source.resolved === "object" ? source.resolved : null;

  const hasExplicitAppName =
    typeof source.appName === "string" && source.appName.trim() !== "";
  const nextAppName = hasExplicitAppName
    ? normalizeAppBrandingName(source.appName)
    : normalizeAppBrandingName(previousRaw?.appName || DEFAULT_APP_NAME);

  const baseRaw = previousRaw && typeof previousRaw === "object"
    ? { ...DEFAULT_BRANDING_TEMPLATES, ...previousRaw }
    : { ...DEFAULT_BRANDING_TEMPLATES };

  const raw = { ...baseRaw, appName: nextAppName };
  for (const key of TEMPLATE_KEYS) {
    if (key === "appName") continue;
    const candidate = source[key];
    if (typeof candidate === "string") {
      const trimmed = candidate.trim();
      if (trimmed || OPTIONAL_TEXT_FIELDS.has(key)) {
        raw[key] = trimmed;
      } else {
        raw[key] = DEFAULT_BRANDING_TEMPLATES[key];
      }
    }
  }

  const resolved = { appName: nextAppName };
  for (const key of TEMPLATE_KEYS) {
    if (key === "appName") continue;
    const templateValue = raw[key];
    const backendResolvedValue = resolvedSource?.[key];
    if (typeof backendResolvedValue === "string" && !hasPlaceholdersChanged(templateValue, resolvedSource[key], nextAppName)) {
      resolved[key] = backendResolvedValue;
    } else {
      resolved[key] = resolveBrandingPlaceholders(templateValue, nextAppName);
    }
  }

  resolved.resolvedLogoUrl = resolved.logoUrl ? assetUrl(resolved.logoUrl) : "";
  resolved.resolvedFaviconUrl = resolved.faviconUrl ? assetUrl(resolved.faviconUrl) : "";
  resolved.supportEmail =
    typeof source.supportEmail === "string" ? source.supportEmail : "";
  resolved.supportPhone =
    typeof source.supportPhone === "string" ? source.supportPhone : "";
  resolved.address =
    typeof source.address === "string" ? source.address : "";
  resolved.raw = raw;
  resolved.templates = raw;
  resolved.updatedAt = source.updatedAt ?? previousRaw?.updatedAt ?? null;
  return resolved;
}

function hasPlaceholdersChanged(template, resolvedValue, appName) {
  if (typeof template !== "string") return true;
  return resolveBrandingPlaceholders(template, appName) !== resolvedValue;
}

let currentBranding = buildBrandingState(DEFAULT_BRANDING_TEMPLATES);
let hasLoadedFromApi = false;
let hasSettledInitialLoad = false;
let inFlightLoad = null;
const listeners = new Set();

function notifyListeners() {
  listeners.forEach((listener) => {
    try {
      listener(currentBranding);
    } catch {
      // Ignore listener errors so other subscribers stay in sync.
    }
  });
}

export function getCurrentAppName() {
  return currentBranding.appName || DEFAULT_APP_NAME;
}

export function getCurrentBranding() {
  return currentBranding;
}

export function setAppBrandingName(nextName) {
  const normalized = normalizeAppBrandingName(nextName);
  hasLoadedFromApi = true;
  const updated = buildBrandingState(
    {
      ...currentBranding.raw,
      appName: normalized,
      supportEmail: currentBranding.supportEmail,
      supportPhone: currentBranding.supportPhone,
      address: currentBranding.address,
    },
    currentBranding.raw
  );
  if (
    updated.appName === currentBranding.appName &&
    JSON.stringify(updated.raw) === JSON.stringify(currentBranding.raw)
  ) {
    return currentBranding.appName;
  }
  currentBranding = updated;
  notifyListeners();
  return currentBranding.appName;
}

export function setAppBrandingConfig(nextConfig) {
  if (!nextConfig || typeof nextConfig !== "object") {
    return currentBranding;
  }
  hasLoadedFromApi = true;
  const source = nextConfig.resolved && !nextConfig.appFullName
    ? nextConfig.resolved
    : nextConfig;
  const contactSeed = {};
  for (const key of ["supportEmail", "supportPhone", "address"]) {
    contactSeed[key] = Object.prototype.hasOwnProperty.call(source, key)
      ? source[key]
      : currentBranding[key];
  }
  const nextRawSeed = { ...source, ...contactSeed };
  const nextState = buildBrandingState(
    nextRawSeed,
    Object.keys(nextRawSeed).length <= 2 ? currentBranding.raw : null
  );
  currentBranding = nextState;
  notifyListeners();
  return currentBranding;
}

export function formatAppTitle(pageTitle = "", appNameOrTitle = getCurrentAppName()) {
  const brand = normalizeAppBrandingName(appNameOrTitle);
  const title = String(pageTitle ?? "").trim();
  if (!title || title.toLowerCase() === brand.toLowerCase()) {
    return brand;
  }
  return `${title} | ${brand}`;
}

export async function loadAppBranding({ force = false } = {}) {
  if (hasLoadedFromApi && !force) {
    return currentBranding.appName;
  }
  if (inFlightLoad && !force) {
    return inFlightLoad;
  }

  inFlightLoad = (async () => {
    try {
      const response = await fetch(apiUrl("settings/public"), {
        method: "GET",
        headers: { Accept: "application/json" },
        cache: "no-store",
      });

      if (!response.ok) {
        return currentBranding.appName;
      }

      const data = await response.json();
      if (data && typeof data === "object") {
        // When partial payload (e.g. only { appName }) arrives, merge into default templates cleanly.
        const isPartialAppOnly = Object.keys(data).every((k) => k === "appName" || k === "updatedAt");
        if (isPartialAppOnly && typeof data.appName === "string") {
          return setAppBrandingName(data.appName);
        }
        const next = setAppBrandingConfig(data);
        return next.appName;
      }
      hasLoadedFromApi = true;
      return currentBranding.appName;
    } catch {
      return currentBranding.appName;
    } finally {
      hasSettledInitialLoad = true;
      inFlightLoad = null;
      notifyListeners();
    }
  })();

  return inFlightLoad;
}

export function resetAppBrandingForTest() {
  currentBranding = buildBrandingState(DEFAULT_BRANDING_TEMPLATES);
  hasLoadedFromApi = false;
  hasSettledInitialLoad = false;
  inFlightLoad = null;
  notifyListeners();
}

const AppBrandingContext = createContext(null);

export function AppBrandingProvider({ children }) {
  const brandingState = useAppBrandingSubscription();

  useEffect(() => {
    if (!hasLoadedFromApi) {
      loadAppBranding().catch(() => {});
    }
  }, []);

  const value = useMemo(() => brandingState, [brandingState]);
  return (
    <AppBrandingContext.Provider value={value}>
      {children}
    </AppBrandingContext.Provider>
  );
}

function useAppBrandingSubscription() {
  const [branding, setBranding] = useState(() => getCurrentBranding());

  useEffect(() => {
    let active = true;
    const handleChange = (nextBranding) => {
      if (active) setBranding(nextBranding);
    };

    listeners.add(handleChange);
    setBranding(getCurrentBranding());

    if (!hasLoadedFromApi) {
      loadAppBranding().catch(() => {});
    }

    return () => {
      active = false;
      listeners.delete(handleChange);
    };
  }, []);

  return {
    appName: branding.appName,
    branding,
    isBrandingLoaded: hasLoadedFromApi || hasSettledInitialLoad,
    defaultAppName: DEFAULT_APP_NAME,
    defaultTemplates: DEFAULT_BRANDING_TEMPLATES,
    isDefaultBrand: branding.appName === DEFAULT_APP_NAME && !branding.logoUrl && !branding.faviconUrl,
    refreshAppBranding: () => loadAppBranding({ force: true }),
    resolvePlaceholders: (val, customAppName) =>
      resolveBrandingPlaceholders(val, customAppName || branding.appName),
  };
}

export function useAppBranding() {
  const ctx = useContext(AppBrandingContext);
  const fallback = useAppBrandingSubscription();
  return ctx || fallback;
}
