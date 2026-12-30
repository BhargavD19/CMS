import React from "react";
import "@testing-library/jest-dom";
import { act, render, screen, waitFor } from "@testing-library/react";
import {
  DEFAULT_APP_NAME,
  formatAppTitle,
  getCurrentAppName,
  loadAppBranding,
  normalizeAppBrandingName,
  resetAppBrandingForTest,
  setAppBrandingName,
  useAppBranding,
} from "./appBranding";
import LandingPage from "../Landing/LandingPage";
import { TermsAndConditionsPage, PrivacyPolicyPage } from "../Legal/LegalPage";

jest.mock(
  "react-router-dom",
  () => ({
    Link: ({ to, children, ...rest }) => (
      <a href={typeof to === "string" ? to : "#"} {...rest}>
        {children}
      </a>
    ),
  }),
  { virtual: true }
);

function BrandingProbe() {
  const { appName } = useAppBranding();
  return <span data-testid="brand-probe">{appName}</span>;
}

describe("Centralized app branding", () => {
  const originalFetch = global.fetch;

  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    resetAppBrandingForTest();
    global.fetch = jest.fn();
  });

  afterEach(() => {
    global.fetch = originalFetch;
    jest.restoreAllMocks();
  });

  test("falls back safely to Pulseleef when public branding API is unavailable", async () => {
    global.fetch.mockRejectedValueOnce(new Error("Network offline"));

    const resolved = await loadAppBranding({ force: true });

    expect(resolved).toBe(DEFAULT_APP_NAME);
    expect(getCurrentAppName()).toBe("Pulseleef");
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
  });

  test("loads public branding without auth headers and normalizes legacy CMS names", async () => {
    localStorage.setItem("token", "sensitive-jwt-token");
    global.fetch.mockResolvedValueOnce({
      ok: true,
      json: async () => ({ appName: "CMS" }),
    });

    const loaded = await loadAppBranding({ force: true });

    expect(loaded).toBe("Pulseleef");
    expect(global.fetch).toHaveBeenCalledTimes(1);
    const [requestUrl, requestInit] = global.fetch.mock.calls[0];
    expect(requestUrl).toMatch(/\/api\/settings\/public$/);
    expect(requestInit.headers?.Authorization).toBeUndefined();
  });

  test("propagates dynamic custom app name updates to subscribed components", async () => {
    global.fetch.mockResolvedValueOnce({
      ok: true,
      json: async () => ({ appName: "Pulseleef Specialty" }),
    });

    render(<BrandingProbe />);

    await waitFor(() => {
      expect(screen.getByTestId("brand-probe")).toHaveTextContent("Pulseleef Specialty");
    });

    act(() => {
      setAppBrandingName("Apex Care");
    });

    expect(screen.getByTestId("brand-probe")).toHaveTextContent("Apex Care");
    expect(formatAppTitle("", "Pulseleef")).toBe("Pulseleef");
    expect(formatAppTitle("Login", "Pulseleef")).toBe("Login | Pulseleef");
    expect(normalizeAppBrandingName("Clinic Management System")).toBe("Pulseleef");
  });

  test("renders LandingPage and legal pages with Pulseleef branding and legal routes", async () => {
    global.fetch.mockResolvedValue({
      ok: true,
      json: async () => ({ appName: "Pulseleef" }),
    });

    const { unmount } = render(<LandingPage />);

    await waitFor(() => {
      expect(screen.getByText("Pulseleef", { selector: ".landing-footer-brand strong" })).toBeInTheDocument();
    });
    expect(screen.queryByText(/Care Management System/i)).not.toBeInTheDocument();
    expect(screen.getByLabelText("Pulseleef dashboard preview")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Terms & Conditions" })).toHaveAttribute(
      "href",
      "/terms-and-conditions"
    );
    expect(screen.getByRole("link", { name: "Privacy Policy" })).toHaveAttribute(
      "href",
      "/privacy-policy"
    );

    unmount();

    const { rerender } = render(<TermsAndConditionsPage />);
    expect(screen.getByRole("heading", { name: "Terms & Conditions" })).toBeInTheDocument();
    expect(screen.getByText(/^Platform: Pulseleef$/)).toBeInTheDocument();
    expect(screen.queryByText(/Care Management System/i)).not.toBeInTheDocument();

    rerender(<PrivacyPolicyPage />);
    expect(screen.getByRole("heading", { name: "Privacy Policy" })).toBeInTheDocument();
  });
});
