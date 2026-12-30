import React from "react";
import "@testing-library/jest-dom";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import {
  DEFAULT_APP_NAME,
  buildBrandingState,
  formatAppTitle,
  getCurrentAppName,
  loadAppBranding,
  normalizeAppBrandingName,
  resetAppBrandingForTest,
  resolveBrandingPlaceholders,
  setAppBrandingConfig,
  setAppBrandingName,
  useAppBranding,
} from "./appBranding";
import LandingPage from "../Landing/LandingPage";
import { TermsAndConditionsPage, PrivacyPolicyPage } from "../Legal/LegalPage";
import BrandingSettingsTab from "../pages/SUPERADMIN/Settings/BrandingSettingsTab";

jest.mock(
  "react-router-dom",
  () => ({
    Link: ({ to, children, ...rest }) => (
      <a href={typeof to === "string" ? to : "/"} {...rest}>
        {children}
      </a>
    ),
    useNavigate: () => jest.fn(),
    useLocation: () => ({ pathname: "/", state: null, search: "" }),
  }),
  { virtual: true }
);

function BrandingProbe() {
  const { appName, branding } = useAppBranding();
  return (
    <div>
      <span data-testid="brand-probe">{appName}</span>
      <span data-testid="login-heading-probe">{branding.loginHeading}</span>
      <span data-testid="footer-brand-probe">{branding.footerBrandName}</span>
      <span data-testid="browser-title-probe">{branding.browserTitle}</span>
    </div>
  );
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

  test("propagates dynamic custom app name updates to templated branding fields", async () => {
    global.fetch.mockResolvedValueOnce({
      ok: true,
      json: async () => ({ appName: "Pulseleef Specialty" }),
    });

    render(<BrandingProbe />);

    await waitFor(() => {
      expect(screen.getByTestId("brand-probe")).toHaveTextContent("Pulseleef Specialty");
    });
    expect(screen.getByTestId("login-heading-probe")).toHaveTextContent("Pulseleef Specialty Login");
    expect(screen.getByTestId("footer-brand-probe")).toHaveTextContent(
      "Pulseleef Specialty Care Management System"
    );

    act(() => {
      setAppBrandingName("Apex Care");
    });

    expect(screen.getByTestId("brand-probe")).toHaveTextContent("Apex Care");
    expect(screen.getByTestId("login-heading-probe")).toHaveTextContent("Apex Care Login");
    expect(screen.getByTestId("browser-title-probe")).toHaveTextContent("Apex Care");
    expect(formatAppTitle("", "Pulseleef")).toBe("Pulseleef");
    expect(formatAppTitle("Login", "Pulseleef")).toBe("Login | Pulseleef");
    expect(normalizeAppBrandingName("Clinic Management System")).toBe("Pulseleef");
    expect(resolveBrandingPlaceholders("Welcome back to {{appName}}", "NovaHealth")).toBe(
      "Welcome back to NovaHealth"
    );
  });

  test("preserves customized copy when AppName changes while resolving placeholders", () => {
    const first = buildBrandingState({
      appName: "NovaCare",
      heroHeading: "Explicitly Custom Hero Headline",
      loginHeading: "{{appName}} Staff Portal Login",
      footerBrandName: "{{appName}} Care Management System",
    });

    expect(first.heroHeading).toBe("Explicitly Custom Hero Headline");
    expect(first.loginHeading).toBe("NovaCare Staff Portal Login");

    const afterRename = buildBrandingState({ appName: "MedCloud" }, first.raw);
    expect(afterRename.heroHeading).toBe("Explicitly Custom Hero Headline");
    expect(afterRename.loginHeading).toBe("MedCloud Staff Portal Login");
    expect(afterRename.footerBrandName).toBe("MedCloud Care Management System");
  });

  test("renders LandingPage with default Section 5 branding and updates dynamically from public config", async () => {
    global.fetch.mockResolvedValue({
      ok: true,
      json: async () => ({
        appName: "Pulseleef",
        appFullName: "Pulseleef Care Management System",
        appTagline: "Care Management System",
        browserTitle: "Pulseleef",
        footerBrandName: "Pulseleef Care Management System",
      }),
    });

    const { unmount } = render(<LandingPage />);

    await waitFor(() => {
      expect(
        screen.getByText("Pulseleef", { selector: ".landing-brand-text strong" })
      ).toBeInTheDocument();
    });
    expect(
      screen.getByText("Pulseleef Care Management System", {
        selector: ".landing-footer-brand strong",
      })
    ).toBeInTheDocument();
    expect(screen.getByLabelText("Pulseleef dashboard preview")).toBeInTheDocument();

    act(() => {
      setAppBrandingConfig({
        appName: "Vitalis",
        headerBrandName: "Vitalis Health",
        headerTagline: "Cloud OPD Suite",
        heroBadgeText: "NEXT-GEN CLINICS",
        heroHeading: "Unified Multi-Branch Hospital Operations",
        heroDescription: "Connect clinics, labs, pharmacies and patients cleanly.",
        staffPortalButtonText: "Enter Staff Portal",
        patientRegisterButtonText: "Enroll Patient",
        dashboardPreviewBrandName: "Vitalis Console",
        modulesSectionHeading: "Clinical Suites",
        modulesSectionDescription: "Tailored clinical modules.",
        rolesSectionHeading: "EVERY CARE ROLE",
        featuresSectionHeading: "Operational Analytics",
        featuresSectionDescription: "Real-time clinical metrics.",
        footerBrandName: "Vitalis Medical Systems",
        footerHeading: "Trusted Hospital Platform",
        footerDescription: "24/7 clinical coordination",
        copyrightText: "© 2026 Vitalis Medical Systems",
        logoUrl: "/uploads/branding/logo-vitalis.png",
      });
    });

    expect(
      screen.getByText("Vitalis Health", { selector: ".landing-brand-text strong" })
    ).toBeInTheDocument();
    expect(screen.getByText("Cloud OPD Suite")).toBeInTheDocument();
    expect(screen.getByText("NEXT-GEN CLINICS")).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { name: "Unified Multi-Branch Hospital Operations" })
    ).toBeInTheDocument();
    expect(screen.getByText("Enter Staff Portal")).toBeInTheDocument();
    expect(screen.getByText("Enroll Patient")).toBeInTheDocument();
    expect(screen.getByLabelText("Vitalis Console dashboard preview")).toBeInTheDocument();
    expect(screen.getByText("Clinical Suites")).toBeInTheDocument();
    expect(screen.getByText("Operational Analytics")).toBeInTheDocument();
    expect(
      screen.getByText("Vitalis Medical Systems", { selector: ".landing-footer-brand strong" })
    ).toBeInTheDocument();
    expect(screen.getByText("© 2026 Vitalis Medical Systems")).toBeInTheDocument();

    unmount();

    const { rerender } = render(<TermsAndConditionsPage />);
    expect(screen.getByRole("heading", { name: "Terms & Conditions" })).toBeInTheDocument();
    expect(screen.getByText(/^Platform: Vitalis$/)).toBeInTheDocument();

    rerender(<PrivacyPolicyPage />);
    expect(screen.getByRole("heading", { name: "Privacy Policy" })).toBeInTheDocument();
  });

  test("BrandingSettingsTab supports live preview, confirmation before reset, and saves via API", async () => {
    const savedResponse = {
      message: "Branding settings saved.",
      branding: {
        appName: "NovaCare",
        appFullName: "{{appName}} Care Management System",
        loginHeading: "NovaCare Staff Login",
        browserTitle: "{{appName}}",
      },
    };

    global.fetch.mockImplementation((url, init = {}) => {
      const target = String(url);
      if (target.endsWith("/api/settings/branding") && init.method === "PUT") {
        return Promise.resolve({
          ok: true,
          text: async () => JSON.stringify(savedResponse),
        });
      }
      if (target.endsWith("/api/settings/branding/reset") && init.method === "POST") {
        return Promise.resolve({
          ok: true,
          text: async () =>
            JSON.stringify({
              message: "Branding settings reset to default values.",
              branding: { appName: "Pulseleef", loginHeading: "{{appName}} Login" },
            }),
        });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({ appName: "NovaCare", loginHeading: "NovaCare Staff Login" }),
      });
    });

    const onSaved = jest.fn();
    render(<BrandingSettingsTab initialBranding={{ appName: "Pulseleef" }} onSaved={onSaved} />);

    expect(screen.getByRole("region", { name: "General Branding" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Landing Page Settings" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Login Page Settings" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Additional Page Settings" })).toBeInTheDocument();

    const preview = screen.getByLabelText("Live Preview");
    expect(within(preview).getByText("Pulseleef Login")).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText(/Application Name/i), {
      target: { value: "NovaCare" },
    });
    expect(within(preview).getByText("NovaCare Login")).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText(/Login Page Heading/i), {
      target: { value: "NovaCare Staff Login" },
    });
    expect(within(preview).getByText("NovaCare Staff Login")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: /Save Changes/i }));

    await waitFor(() => {
      expect(onSaved).toHaveBeenCalledWith(savedResponse.branding);
    });

    // Reset requires explicit confirmation before invoking backend reset API.
    fireEvent.click(screen.getByRole("button", { name: /Reset to Default/i }));
    const dialog = screen.getByRole("dialog");
    expect(within(dialog).getByText(/Reset Branding Settings to Default/i)).toBeInTheDocument();

    fireEvent.click(within(dialog).getByRole("button", { name: /Confirm Reset/i }));

    await waitFor(() => {
      expect(global.fetch).toHaveBeenCalledWith(
        expect.stringMatching(/\/api\/settings\/branding\/reset$/),
        expect.objectContaining({ method: "POST" })
      );
    });
  });
});
