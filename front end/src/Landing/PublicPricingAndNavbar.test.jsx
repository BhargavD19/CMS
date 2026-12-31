import React from "react";
import "@testing-library/jest-dom";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import PublicNavbar from "../components/PublicNavbar";
import SubscriptionPlans from "./SubscriptionPlans";
import SubscriptionCheckoutPage from "./SubscriptionCheckoutPage";
import * as subscriptionFlow from "../utils/subscriptionFlow";

let mockLocation = { pathname: "/plans", search: "", state: null };
let mockParams = { planId: "101" };
const mockNavigate = jest.fn();

jest.mock(
  "react-router-dom",
  () => ({
    Link: ({ to, children, ...rest }) => (
      <a href={typeof to === "string" ? to : "/"} {...rest}>
        {children}
      </a>
    ),
    useLocation: () => mockLocation,
    useNavigate: () => mockNavigate,
    useParams: () => mockParams,
  }),
  { virtual: true }
);

jest.mock("../config/appBranding", () => ({
  useAppBranding: () => ({
    appName: "Pulseleef",
    branding: { headerBrandName: "Pulseleef", headerTagline: "Clinic Operating System" },
  }),
}));

jest.mock("../components/BrandLogo", () => () => <span data-testid="brand-logo" />);
jest.mock("../components/payments/AdminRegistration", () => () => (
  <div data-testid="admin-registration" />
));

const buildSamplePublicPlans = () => [
  {
    id: 101,
    subscriptionPlanId: 101,
    name: "Free - Without Lab - Without Pharmacy - Monthly",
    planType: "Free",
    isFree: true,
    durationMonths: 1,
    billingCycle: "Monthly",
    includesCms: true,
    includesLab: false,
    includesPharmacy: false,
    price: 0,
    maxBranches: 1,
    dailyAppointmentLimit: 15,
    benefits: ["OPD patient registration", "Digital prescriptions"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 201,
    subscriptionPlanId: 201,
    name: "Basic - Without Lab - Without Pharmacy - Monthly",
    planType: "Basic",
    isFree: false,
    durationMonths: 1,
    billingCycle: "Monthly",
    includesCms: true,
    includesLab: false,
    includesPharmacy: false,
    price: 1000,
    maxBranches: 2,
    dailyAppointmentLimit: 30,
    benefits: ["Appointment queue", "OPD invoicing"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 202,
    subscriptionPlanId: 202,
    name: "Basic - Without Lab - Without Pharmacy - Yearly",
    planType: "Basic",
    isFree: false,
    durationMonths: 12,
    billingCycle: "Yearly",
    includesCms: true,
    includesLab: false,
    includesPharmacy: false,
    price: 9600,
    maxBranches: 2,
    dailyAppointmentLimit: 30,
    benefits: ["Appointment queue", "OPD invoicing"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 203,
    subscriptionPlanId: 203,
    name: "Basic - Without Lab - Without Pharmacy - 3 Months",
    planType: "Basic",
    isFree: false,
    durationMonths: 3,
    billingCycle: "3 Months",
    includesCms: true,
    includesLab: false,
    includesPharmacy: false,
    price: 2799,
    maxBranches: 2,
    dailyAppointmentLimit: 30,
    benefits: ["Should stay hidden on public pricing"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 301,
    subscriptionPlanId: 301,
    name: "Super - Without Lab - Without Pharmacy - Monthly",
    planType: "Super",
    isFree: false,
    durationMonths: 1,
    billingCycle: "Monthly",
    includesCms: true,
    includesLab: false,
    includesPharmacy: false,
    price: 2500,
    maxBranches: 5,
    dailyAppointmentLimit: 75,
    benefits: ["Role-based permissions", "Multi-branch desk"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 302,
    subscriptionPlanId: 302,
    name: "Super - With Lab - With Pharmacy - Monthly",
    planType: "Super",
    isFree: false,
    durationMonths: 1,
    billingCycle: "Monthly",
    includesCms: true,
    includesLab: true,
    includesPharmacy: true,
    price: 3500,
    maxBranches: 5,
    dailyAppointmentLimit: 75,
    benefits: ["Diagnostics workflow", "Dispensary stock control"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 303,
    subscriptionPlanId: 303,
    name: "Super - With Lab - With Pharmacy - Yearly",
    planType: "Super",
    isFree: false,
    durationMonths: 12,
    billingCycle: "Yearly",
    includesCms: true,
    includesLab: true,
    includesPharmacy: true,
    price: 33600,
    maxBranches: 5,
    dailyAppointmentLimit: 75,
    benefits: ["Diagnostics workflow", "Dispensary stock control"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 401,
    subscriptionPlanId: 401,
    name: "Premium - With Lab - With Pharmacy - Monthly",
    planType: "Premium",
    isFree: false,
    durationMonths: 1,
    billingCycle: "Monthly",
    includesCms: true,
    includesLab: true,
    includesPharmacy: true,
    price: 6000,
    maxBranches: 25,
    dailyAppointmentLimit: 1000,
    benefits: ["Enterprise reporting"],
    isActive: true,
    isDeleted: false,
  },
  {
    id: 402,
    subscriptionPlanId: 402,
    name: "Premium - With Lab - With Pharmacy - 6 Months",
    planType: "Premium",
    isFree: false,
    durationMonths: 6,
    billingCycle: "6 Months",
    includesCms: true,
    includesLab: true,
    includesPharmacy: true,
    price: 31000,
    maxBranches: 25,
    dailyAppointmentLimit: 1000,
    benefits: ["6-month internal option"],
    isActive: true,
    isDeleted: false,
  },
];

describe("Public Sticky Navbar & Redesigned Pricing Page", () => {
  beforeEach(() => {
    jest.clearAllMocks();
    localStorage.clear();
    sessionStorage.clear();
    mockLocation = { pathname: "/plans", search: "", state: null };
    mockParams = { planId: "101" };
  });

  test("PublicNavbar uses sticky header, removes Modules, highlights active route, and toggles mobile menu", () => {
    mockLocation = { pathname: "/features", search: "", state: null };
    render(<PublicNavbar />);

    const header = screen.getByRole("banner", { name: "Primary Navigation" });
    expect(header).toHaveClass("landing-nav--sticky");

    const mainNav = screen.getByRole("navigation", { name: "Main navigation" });
    expect(within(mainNav).getByRole("link", { name: "Home" })).toBeInTheDocument();
    expect(within(mainNav).getByRole("link", { name: "Features" })).toHaveClass("is-active");
    expect(within(mainNav).getByRole("link", { name: "Pricing" })).toHaveAttribute("href", "/plans");
    expect(within(mainNav).getByRole("link", { name: "Reports" })).toBeInTheDocument();
    expect(within(mainNav).getByRole("link", { name: "Contact" })).toBeInTheDocument();
    expect(within(mainNav).queryByRole("link", { name: /modules/i })).not.toBeInTheDocument();

    expect(screen.getByRole("link", { name: "Sign In" })).toHaveAttribute("href", "/login");
    expect(screen.getByRole("link", { name: /get started/i })).toHaveAttribute("href", "/plans");

    const toggle = screen.getByRole("button", { name: /open navigation menu/i });
    expect(toggle).toHaveAttribute("aria-expanded", "false");
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute("aria-expanded", "true");

    const mobileNav = screen.getByRole("navigation", { name: "Mobile navigation" });
    expect(within(mobileNav).queryByRole("link", { name: /modules/i })).not.toBeInTheDocument();
    expect(within(mobileNav).getByRole("link", { name: "Pricing" })).toBeInTheDocument();

    fireEvent.keyDown(window, { key: "Escape" });
    expect(screen.queryByRole("navigation", { name: "Mobile navigation" })).not.toBeInTheDocument();
  });

  test("SubscriptionPlans displays 3 tiers with Pulseleef Pricing heading, switches Monthly/Annually with dynamic savings, and selects module options", async () => {
    jest.spyOn(subscriptionFlow, "fetchSubscriptionPlans").mockResolvedValue(buildSamplePublicPlans());
    jest.spyOn(subscriptionFlow, "rememberSubscriptionPlan").mockImplementation(() => {});

    render(<SubscriptionPlans />);

    expect(screen.getByRole("heading", { name: "Pulseleef Pricing" })).toBeInTheDocument();
    expect(screen.queryByText(/Flexible Clinic Subscriptions/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/Transparent pricing for your practice/i)).not.toBeInTheDocument();
    expect(
      screen.queryByText(/Compare plans side by side and choose the capacity and clinical modules that fit your clinic/i)
    ).not.toBeInTheDocument();

    const basicCard = await screen.findByRole("article", { name: "Basic plan" });
    expect(screen.queryByRole("article", { name: "Free plan" })).not.toBeInTheDocument();
    const superCard = screen.getByRole("article", { name: "Super plan" });
    const premiumCard = screen.getByRole("article", { name: "Premium plan" });

    // Default Monthly selection & real database prices; 3-month & 6-month plans hidden.
    expect(within(basicCard).getByText("₹1,000")).toBeInTheDocument();
    expect(within(superCard).getByText("Most Popular")).toBeInTheDocument();
    expect(within(superCard).getByText("₹2,500")).toBeInTheDocument();
    expect(within(premiumCard).getByText("₹6,000")).toBeInTheDocument();
    expect(screen.queryByText(/₹2,799/)).not.toBeInTheDocument();
    expect(screen.queryByText(/₹31,000/)).not.toBeInTheDocument();

    // Super card module option switches price and plan ID dynamically.
    const fullModuleBtn = within(superCard).getByRole("button", { name: "CMS + Lab + Pharmacy" });
    fireEvent.click(fullModuleBtn);
    expect(within(superCard).getByText("₹3,500")).toBeInTheDocument();
    expect(within(superCard).getByText("Laboratory Management & Diagnostic Reports")).toBeInTheDocument();

    fireEvent.click(within(superCard).getByRole("button", { name: /choose plan/i }));
    expect(mockNavigate).toHaveBeenCalledWith("/subscribe/302");

    // Switch to Annually -> loads 12-month backend records, computes real 20% savings, disables Premium (no 12m plan).
    const annualBtn = screen.getByRole("button", { name: /annually/i });
    expect(annualBtn).toHaveTextContent("Save 20%");
    fireEvent.click(annualBtn);

    expect(within(basicCard).getByText("₹9,600")).toBeInTheDocument();
    expect(within(basicCard).getByText(/Save ₹2,400 \(20%\) vs monthly/)).toBeInTheDocument();
    expect(within(superCard).getByText("₹33,600")).toBeInTheDocument();
    expect(within(premiumCard).getByText("Unavailable")).toBeInTheDocument();
    expect(within(premiumCard).getByRole("button", { name: /currently unavailable/i })).toBeDisabled();
  });

  test("SubscriptionPlans never falls back to localStorage on API error and shows Retry", async () => {
    localStorage.setItem(
      "cms_subscription_plans_v1",
      JSON.stringify([{ id: 999, name: "Stale Plan", planType: "Basic", price: 111, isActive: true }])
    );
    const spy = jest.spyOn(subscriptionFlow, "fetchSubscriptionPlans").mockRejectedValueOnce(new Error("Server offline"));

    render(<SubscriptionPlans />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/server offline/i);
    expect(screen.queryByText(/₹111/)).not.toBeInTheDocument();

    spy.mockResolvedValueOnce(buildSamplePublicPlans());
    fireEvent.click(screen.getByRole("button", { name: /retry/i }));
    expect(await screen.findByRole("article", { name: "Basic plan" })).toBeInTheDocument();
  });

  test("SubscriptionCheckoutPage activates Free plan without gateway methods or Cashfree checkout", async () => {
    mockLocation = { pathname: "/subscribe/101", search: "", state: null };
    mockParams = { planId: "101" };

    jest.spyOn(subscriptionFlow, "fetchSubscriptionPlans").mockResolvedValue(buildSamplePublicPlans());
    jest.spyOn(subscriptionFlow, "fetchSubscriptionPaymentMethods").mockResolvedValue({
      gatewayConfigured: false,
      methods: [],
    });
    jest.spyOn(subscriptionFlow, "hasVerifiedAdminSession").mockReturnValue(true);
    jest.spyOn(subscriptionFlow, "fetchAdminSubscriptionAccount").mockResolvedValue({
      hospitalId: 42,
      name: "Clinic Owner",
      email: "owner@clinic.test",
      mobileNumber: "9876543210",
    });
    jest.spyOn(subscriptionFlow, "fetchSubscriptionHistory").mockResolvedValue([]);
    jest.spyOn(subscriptionFlow, "fetchMySubscription").mockResolvedValue({ status: "Active" });

    const activateFreeSpy = jest.spyOn(subscriptionFlow, "activateFreeSubscription").mockResolvedValue({
      subscriptionActive: true,
      planId: 101,
    });
    const paidCheckoutSpy = jest.spyOn(subscriptionFlow, "createSubscriptionCheckout").mockResolvedValue({});

    render(<SubscriptionCheckoutPage />);

    expect(await screen.findByText(/Zero-Cost Free Plan Activation/i)).toBeInTheDocument();
    expect(screen.queryByRole("group", { name: /payment option/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/Online payment is currently unavailable/i)).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole("checkbox"));
    fireEvent.click(screen.getByRole("button", { name: /activate free plan/i }));

    await waitFor(() => {
      expect(activateFreeSpy).toHaveBeenCalledWith({ subscriptionPlanId: 101 });
    });
    expect(paidCheckoutSpy).not.toHaveBeenCalled();
    expect(mockNavigate).toHaveBeenCalledWith("/dashboard", { replace: true });
  });
});
