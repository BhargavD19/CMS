import React from "react";
import "@testing-library/jest-dom";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import LandingPage from "./LandingPage";
import { resetAppBrandingForTest, setAppBrandingConfig } from "../config/appBranding";

let mockLocation = { pathname: "/contact", search: "", hash: "", state: null };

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

describe("Contact Page rendering, dynamic branding, and scroll-lock release", () => {
  const originalFetch = global.fetch;

  beforeEach(() => {
    jest.clearAllMocks();
    mockLocation = { pathname: "/contact", search: "", hash: "", state: null };
    document.body.className = "";
    document.body.style.overflow = "";
    document.body.style.overflowY = "";
    document.body.style.position = "";
    document.documentElement.style.overflow = "";
    document.documentElement.style.overflowY = "";
    resetAppBrandingForTest();
    global.fetch = jest.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        appName: "Pulseleef",
        appFullName: "Pulseleef Care Management System",
        supportEmail: "support@clinic-example.org",
        supportPhone: "+91 9876543210",
        address: "100 Health Plaza, Hyderabad",
      }),
    });
  });

  afterEach(() => {
    global.fetch = originalFetch;
    jest.restoreAllMocks();
  });

  test("renders dedicated Contact page content dynamically from backend settings without Hero/Modules/Reports", async () => {
    render(<LandingPage />);

    expect(screen.getByRole("heading", { level: 1, name: "Contact Pulseleef" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Contact Pulseleef/i })).toBeInTheDocument();

    // Home/Features/Reports sections should not appear on /contact
    expect(screen.queryByText(/One Workspace, From Booking to Billing/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "A Workspace for Each Role" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Keep Operations in View" })).not.toBeInTheDocument();

    // Dynamic contact details loaded from /api/settings/public
    await waitFor(() => {
      expect(screen.getAllByText("support@clinic-example.org").length).toBeGreaterThanOrEqual(2);
    });
    expect(screen.getAllByText("+91 9876543210").length).toBeGreaterThanOrEqual(2);
    expect(screen.getAllByText("100 Health Plaza, Hyderabad").length).toBeGreaterThanOrEqual(2);

    const contactSection = document.getElementById("contact-page");
    expect(within(contactSection).getByRole("link", { name: "support@clinic-example.org" })).toHaveAttribute(
      "href",
      "mailto:support@clinic-example.org"
    );
    expect(within(contactSection).getByRole("link", { name: "+91 9876543210" })).toHaveAttribute(
      "href",
      "tel:+919876543210"
    );

    // Portal & onboarding links and footer remain available
    expect(screen.getByRole("heading", { name: "Direct Portal & Clinic Assistance" })).toBeInTheDocument();
    expect(document.getElementById("contact-section")).toBeInTheDocument();
  });

  test("renders honest empty state when dynamic contact fields are unconfigured", async () => {
    global.fetch = jest.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        appName: "Pulseleef",
        supportEmail: "",
        supportPhone: "",
        address: "",
      }),
    });

    render(<LandingPage />);

    await waitFor(() => {
      expect(screen.getByRole("status")).toHaveTextContent(/not been published/i);
    });
    expect(screen.queryByText(/superadmin@gmail\.com/i)).not.toBeInTheDocument();
  });

  test("releases stale body and root scroll locks on navigation to Contact page", async () => {
    document.body.classList.add("auth-page-no-scroll");
    document.body.style.overflow = "hidden";
    document.body.style.overflowY = "hidden";
    document.documentElement.style.overflow = "hidden";

    render(<LandingPage />);

    await waitFor(() => {
      expect(document.body).not.toHaveClass("auth-page-no-scroll");
    });
    expect(document.body.style.overflow).toBe("");
    expect(document.body.style.overflowY).toBe("");
    expect(document.documentElement.style.overflow).toBe("");

    // Clicking outside closes the mobile menu drawer
    const toggle = screen.getByRole("button", { name: /open navigation menu/i });
    fireEvent.click(toggle);
    expect(screen.getByRole("navigation", { name: "Mobile navigation" })).toBeInTheDocument();
    act(() => {
      fireEvent.pointerDown(document.body);
    });
    expect(screen.queryByRole("navigation", { name: "Mobile navigation" })).not.toBeInTheDocument();

    // Updating branding dynamically updates Contact page details
    act(() => {
      setAppBrandingConfig({
        appName: "Vitalis",
        supportEmail: "care@vitalis.example",
        supportPhone: "8005550199",
        address: "42 Wellness Road",
      });
    });
    expect(screen.getByRole("heading", { level: 1, name: "Contact Vitalis" })).toBeInTheDocument();
    expect(screen.getAllByText("care@vitalis.example").length).toBeGreaterThanOrEqual(2);
  });
});
