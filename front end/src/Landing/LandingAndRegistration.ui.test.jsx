import React from "react";
import "@testing-library/jest-dom";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { resetAppBrandingForTest } from "../config/appBranding";
import LandingPage from "./LandingPage";
import ClinicOwnerRegistrationPage from "./ClinicOwnerRegistrationPage";
import AdminRegistration from "../components/payments/AdminRegistration";
import PasswordField from "../components/PasswordField";
import { API_ENDPOINTS } from "../config/api";
import { refreshAdminSession } from "../utils/adminAuthSession";
import {
  getAdminSubscriptionDestination,
  getSubscriptionReturnPath,
  rememberSubscriptionPlan,
  sanitizeSubscriptionReturnPath,
} from "../utils/subscriptionFlow";

let mockLocation = {
  pathname: "/register/clinic-owner",
  state: { from: "/subscribe/4" },
  search: "",
};

jest.mock(
  "react-router-dom",
  () => ({
    Link: ({ to, children, ...rest }) => (
      <a href={typeof to === "string" ? to : "/"} {...rest}>
        {children}
      </a>
    ),
    useLocation: () => mockLocation,
    useNavigate: () => jest.fn(),
  }),
  { virtual: true }
);

describe("Landing page & Admin registration bug fixes", () => {
  const originalFetch = global.fetch;

  beforeEach(() => {
    sessionStorage.clear();
    localStorage.clear();
    mockLocation = {
      pathname: "/register/clinic-owner",
      state: { from: "/subscribe/4" },
      search: "",
    };
    resetAppBrandingForTest();
    global.fetch = jest.fn().mockResolvedValue({
      ok: true,
      json: async () => ({ appName: "Pulseleef" }),
    });
  });

  afterEach(() => {
    global.fetch = originalFetch;
    jest.restoreAllMocks();
  });

  test("LandingPage renders single step indicators, standardized terminology, semantic footer, and dynamic greeting", () => {
    render(<LandingPage />);

    // Single-badge workflow cards + terminology + billing clarity (BUG-06..09)
    expect(screen.getAllByText(/^Step 01$/i)).toHaveLength(1);
    expect(screen.queryByText("01")).not.toBeInTheDocument();
    expect(screen.queryByText(/Authorised/i)).not.toBeInTheDocument();
    expect(screen.getByText(/Authorized staff and patients/i)).toBeInTheDocument();
    expect(screen.getByText(/outpatient \(OP\), laboratory, and pharmacy billing/i)).toBeInTheDocument();

    // Modules & Operations fixes (BUG-12..17)
    expect(screen.getByRole("heading", { name: "Patient" })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Patient Portal" })).not.toBeInTheDocument();
    expect(screen.getByText(/medicine catalog and stock/i)).toBeInTheDocument();
    expect(screen.queryByText(/catalogue/i)).not.toBeInTheDocument();
    expect(
      screen.getByText("Outpatient (OP), Lab, and Pharmacy Bills", {
        selector: ".landing-insight-pill strong",
      })
    ).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Footer navigation" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Clinical modules overview" })).toBeInTheDocument();

    // BUG-03: local time greeting
    expect(screen.getByText(/Good (morning|afternoon|evening), Admin/i)).toBeInTheDocument();
    // BUG-01: phone preview stays rendered cleanly in DOM (never omitted from responsive layout)
    expect(screen.getByText("Patient records")).toBeInTheDocument();
  });

  test("PasswordField exposes aria-pressed and toggles input visibility", () => {
    render(<PasswordField aria-label="Password input" value="Secret#12" onChange={() => {}} />);
    const input = screen.getByLabelText("Password input");
    const toggle = screen.getByRole("button", { name: "Show password" });

    expect(input).toHaveAttribute("type", "password");
    expect(toggle).toHaveAttribute("aria-pressed", "false");

    fireEvent.click(toggle);
    expect(input).toHaveAttribute("type", "text");
    expect(screen.getByRole("button", { name: "Hide password" })).toHaveAttribute("aria-pressed", "true");
  });

  test("AdminRegistration avoids browser draft storage, validates backend-matching rules & consent, and syncs backend 429 cooldown", async () => {
    const fetchMock = jest.fn().mockImplementation((url) => {
      if (String(url).includes("/api/auth/admin/register")) {
        return Promise.resolve({
          ok: true,
          text: async () =>
            JSON.stringify({
              success: true,
              message: "OTP sent",
              resendCooldownSeconds: 30,
            }),
        });
      }
      if (String(url).includes("/api/auth/admin/resend-otp")) {
        return Promise.resolve({
          ok: false,
          status: 429,
          text: async () =>
            JSON.stringify({
              message: "Please wait 22 seconds before requesting a new OTP.",
              retryAfterSeconds: 22,
            }),
        });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({ appName: "Pulseleef" }),
      });
    });
    global.fetch = fetchMock;

    render(<ClinicOwnerRegistrationPage />);

    // No duplicate instructional sentence in standalone view (BUG-18)
    expect(
      screen.queryByText("Create and verify an Admin account before purchasing a subscription.")
    ).not.toBeInTheDocument();
    expect(screen.getByText("+91")).toBeInTheDocument();
    expect(screen.getByText(/8 to 100 characters required/i)).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText(/Admin name/i), { target: { value: "Dr. Meera Rao" } });
    fireEvent.change(screen.getByLabelText(/Registration email/i), { target: { value: "meera@clinic.com" } });
    fireEvent.change(screen.getByLabelText(/Mobile number/i), { target: { value: "9876543210" } });
    fireEvent.change(screen.getByLabelText(/^Registration password/i), { target: { value: "StrongPass1" } });

    // BUG-24: zero browser storage persistence while drafting!
    expect(sessionStorage.getItem("cmsAdminRegistrationDraft")).toBeNull();
    expect(localStorage.getItem("cmsAdminRegistrationDraft")).toBeNull();
    expect(sessionStorage.getItem("cmsAdminRegistration")).toBeNull();

    // BUG-19: international/invalid mobile is rejected cleanly before API submit
    fireEvent.change(screen.getByLabelText(/Mobile number/i), { target: { value: "+14155552671" } });
    fireEvent.click(screen.getByRole("button", { name: "Register Admin" }));
    expect(screen.getByRole("alert")).toHaveTextContent(/10-digit Indian mobile number/i);
    expect(
      fetchMock.mock.calls.filter(([url]) => String(url).includes("/api/auth/admin/register"))
    ).toHaveLength(0);

    fireEvent.change(screen.getByLabelText(/Mobile number/i), { target: { value: "9876543210" } });

    // BUG-22: Terms consent required before register API call
    fireEvent.click(screen.getByRole("button", { name: "Register Admin" }));
    expect(screen.getByRole("alert")).toHaveTextContent(/Terms & Conditions/i);
    expect(
      fetchMock.mock.calls.filter(([url]) => String(url).includes("/api/auth/admin/register"))
    ).toHaveLength(0);

    // Accepting Terms sends acceptTerms: true to backend
    fireEvent.click(screen.getByRole("checkbox"));
    fireEvent.click(screen.getByRole("button", { name: "Register Admin" }));

    await waitFor(() => {
      expect(screen.getByLabelText(/Registration OTP/i)).toBeInTheDocument();
    });

    const registerCall = fetchMock.mock.calls.find(([url]) =>
      String(url).includes("/api/auth/admin/register")
    );
    expect(JSON.parse(registerCall[1].body)).toMatchObject({
      name: "Dr. Meera Rao",
      email: "meera@clinic.com",
      mobileNumber: "9876543210",
      acceptTerms: true,
    });
    expect(screen.getByRole("button", { name: /Resend registration OTP \(30s\)/i })).toBeDisabled();

    // Verify Already registered -> Resend OTP syncs countdown with backend 429 retryAfterSeconds (BUG-23)
    fireEvent.click(screen.getByRole("button", { name: "Back to registration" }));
    fireEvent.change(screen.getByLabelText(/Mobile number/i), { target: { value: "9876543210" } });
    render(<AdminRegistration standalone returnTo="/subscribe/4" />);
    const verifyButtons = screen.getAllByRole("button", { name: "Already registered? Verify email" });
    fireEvent.click(verifyButtons[verifyButtons.length - 1]);
    const emailInputs = screen.getAllByLabelText(/Registration email/i);
    fireEvent.change(emailInputs[emailInputs.length - 1], { target: { value: "meera@clinic.com" } });
    const resendBtn = screen.getByRole("button", { name: "Resend registration OTP" });
    fireEvent.click(resendBtn);
    await waitFor(() => {
      expect(screen.getByRole("button", { name: /Resend registration OTP \(22s\)/i })).toBeDisabled();
    });
  });

  test("rejects open redirects and never caches client plan pricing in sessionStorage", () => {
    expect(sanitizeSubscriptionReturnPath("/subscribe/12")).toBe("/subscribe/12");
    expect(sanitizeSubscriptionReturnPath("/plans")).toBe("/plans");
    expect(sanitizeSubscriptionReturnPath("https://evil.com")).toBe("");
    expect(sanitizeSubscriptionReturnPath("//evil.com/plans")).toBe("");
    expect(sanitizeSubscriptionReturnPath(["javascript", "alert(1)"].join(":"))).toBe("");
    expect(sanitizeSubscriptionReturnPath("/superadmin/settings")).toBe("");

    sessionStorage.setItem("cmsSubscriptionReturnPath", "/subscribe/7");
    expect(getSubscriptionReturnPath("https://evil.com")).toBe("");
    expect(getSubscriptionReturnPath()).toBe("/subscribe/7");

    rememberSubscriptionPlan({ id: 9, name: "Pro", price: 999 });
    expect(sessionStorage.getItem("cmsSelectedSubscriptionPlan")).toBeNull();
    expect(sessionStorage.getItem("cmsSubscriptionReturnPath")).toBe("/subscribe/9");

    // ClinicOwnerRegistrationPage ignores malicious redirect param safely
    mockLocation = {
      pathname: "/register/clinic-owner",
      state: { from: "https://evil.com/phish" },
      search: "",
    };
    render(<ClinicOwnerRegistrationPage />);
    expect(screen.getByText(/Unsupported redirect destination was ignored/i)).toBeInTheDocument();
  });

  test("warns before navigating away when AdminRegistration has unsaved input", () => {
    const confirmSpy = jest.spyOn(window, "confirm").mockReturnValue(false);
    render(<AdminRegistration standalone returnTo="/subscribe/4" />);

    fireEvent.change(screen.getByLabelText(/Admin name/i), { target: { value: "Dr. Ananya" } });
    fireEvent.click(screen.getByRole("link", { name: "Sign in to choose your plan" }));

    expect(confirmSpy).toHaveBeenCalledTimes(1);
    confirmSpy.mockRestore();
  });

  test("configures Auth/refresh-token, refreshes session claims, and preserves subscription return path through clinic onboarding", async () => {
    expect(API_ENDPOINTS.auth.refreshToken).toBe("Auth/refresh-token");

    // Step 1: Before clinic assignment, return path stays preserved cleanly while redirecting to /clinic/setup.
    localStorage.clear();
    sessionStorage.clear();
    expect(await getAdminSubscriptionDestination("/subscribe/5")).toBe("/clinic/setup");
    expect(sessionStorage.getItem("cmsSubscriptionReturnPath")).toBe("/subscribe/5");

    // Step 2: Mock POST /api/Auth/refresh-token returning new JWT + HospitalId claim.
    const toBase64 = (obj) => Buffer.from(JSON.stringify(obj)).toString("base64url");
    const preClinicJwt = `${toBase64({ alg: "HS256", typ: "JWT" })}.${toBase64({ userId: "42", role: "Admin" })}.sig`;
    const refreshedJwt = `${toBase64({ alg: "HS256", typ: "JWT" })}.${toBase64({ userId: "42", role: "Admin", HospitalId: "7" })}.sig`;
    sessionStorage.setItem("adminToken", preClinicJwt);
    global.fetch = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      text: async () =>
        JSON.stringify({
          token: refreshedJwt,
          userId: 42,
          hospitalId: 7,
          hospitalName: "Sunrise Clinic",
          email: "owner@sunrise.test",
          name: "Dr. Owner",
        }),
    });

    const refreshed = await refreshAdminSession();
    expect(global.fetch).toHaveBeenCalledWith(
      expect.stringMatching(/\/api\/Auth\/refresh-token$/),
      expect.objectContaining({ method: "POST" })
    );
    expect(refreshed.token).toBe(refreshedJwt);
    expect(refreshed.hospitalId).toBe(7);
    expect(sessionStorage.getItem("adminToken")).toBe(refreshedJwt);
    expect(sessionStorage.getItem("hospitalId")).toBe("7");

    // Step 3: Now that hospitalId is assigned, getAdminSubscriptionDestination consumes and returns /subscribe/5.
    expect(await getAdminSubscriptionDestination()).toBe("/subscribe/5");
    expect(sessionStorage.getItem("cmsSubscriptionReturnPath")).toBeNull();

    // Step 4: Verify refresh failure surfaces HTTP status cleanly without looping.
    global.fetch = jest.fn().mockResolvedValue({
      ok: false,
      status: 403,
      text: async () => JSON.stringify({ message: "Verify your email before refreshing your token." }),
    });
    await expect(refreshAdminSession()).rejects.toMatchObject({ status: 403 });
  });
});
