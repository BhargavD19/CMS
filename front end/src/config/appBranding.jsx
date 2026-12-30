import { useEffect, useState } from "react";
import { apiUrl } from "./api";

export const DEFAULT_APP_NAME = "Pulseleef";

const LEGACY_DEFAULT_APP_NAMES = new Set([
  "cms",
  "cms platform",
  "clinic management system",
  "cms care management system",
]);

let currentAppName = DEFAULT_APP_NAME;
let hasLoadedFromApi = false;
let inFlightLoad = null;
const listeners = new Set();

function notifyListeners() {
  listeners.forEach((listener) => {
    try {
      listener(currentAppName);
    } catch {
      // Ignore listener errors so other subscribers stay in sync.
    }
  });
}

export function normalizeAppBrandingName(value) {
  const trimmed = String(value ?? "").trim();
  if (!trimmed) return DEFAULT_APP_NAME;
  if (LEGACY_DEFAULT_APP_NAMES.has(trimmed.toLowerCase())) {
    return DEFAULT_APP_NAME;
  }
  return trimmed;
}

export function getCurrentAppName() {
  return currentAppName || DEFAULT_APP_NAME;
}

export function setAppBrandingName(nextName) {
  const normalized = normalizeAppBrandingName(nextName);
  hasLoadedFromApi = true;
  if (normalized === currentAppName) {
    return currentAppName;
  }
  currentAppName = normalized;
  notifyListeners();
  return currentAppName;
}

export function formatAppTitle(pageTitle = "", appName = getCurrentAppName()) {
  const brand = normalizeAppBrandingName(appName);
  const title = String(pageTitle ?? "").trim();
  if (!title || title.toLowerCase() === brand.toLowerCase()) {
    return brand;
  }
  return `${title} | ${brand}`;
}

export async function loadAppBranding({ force = false } = {}) {
  if (hasLoadedFromApi && !force) {
    return currentAppName;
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
        return currentAppName;
      }

      const data = await response.json();
      if (data && typeof data.appName === "string") {
        return setAppBrandingName(data.appName);
      }
      hasLoadedFromApi = true;
      return currentAppName;
    } catch {
      return currentAppName;
    } finally {
      inFlightLoad = null;
    }
  })();

  return inFlightLoad;
}

export function resetAppBrandingForTest() {
  currentAppName = DEFAULT_APP_NAME;
  hasLoadedFromApi = false;
  inFlightLoad = null;
  notifyListeners();
}

export function useAppBranding() {
  const [appName, setAppName] = useState(() => getCurrentAppName());

  useEffect(() => {
    let active = true;
    const handleChange = (nextName) => {
      if (active) setAppName(nextName);
    };

    listeners.add(handleChange);
    setAppName(getCurrentAppName());

    if (!hasLoadedFromApi) {
      loadAppBranding().catch(() => {});
    }

    return () => {
      active = false;
      listeners.delete(handleChange);
    };
  }, []);

  return {
    appName,
    defaultAppName: DEFAULT_APP_NAME,
    isDefaultBrand: appName === DEFAULT_APP_NAME,
    refreshAppBranding: () => loadAppBranding({ force: true }),
  };
}
