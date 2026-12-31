import React from "react";
import "@testing-library/jest-dom";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import Subscriptions from "./Subscriptions";
import { ToastProvider } from "../../../components/ToastProvider";
import * as superAdminApi from "../superAdminApi";
import * as subscriptionFlow from "../../../utils/subscriptionFlow";

jest.mock(
  "react-router-dom",
  () => ({
    useSearchParams: () => [new URLSearchParams(), jest.fn()],
  }),
  { virtual: true }
);

jest.mock("../../../config/appBranding", () => ({
  useAppBranding: () => ({ appName: "Pulseleef" }),
}));

jest.mock("../../../components/payments/PaymentAdministration", () => () => (
  <div data-testid="payment-administration" />
));

const buildSamplePlans = () => [
  {
    id: 11,
    subscriptionPlanId: 11,
    name: "Basic - Without Lab - Without Pharmacy - Monthly",
    planType: "Basic",
    includesCms: true,
    includesLab: false,
    includesPharmacy: false,
    durationMonths: 1,
    billingCycle: "Monthly",
    price: 499,
    maxBranches: 2,
    dailyAppointmentLimit: 30,
    benefits: ["Core OPD", "Billing"],
    isActive: true,
    version: 1,
    updatedAt: "2026-12-30T10:00:00Z",
  },
  {
    id: 12,
    subscriptionPlanId: 12,
    name: "Super - With Lab - With Pharmacy - 3 Months",
    planType: "Super",
    includesCms: true,
    includesLab: true,
    includesPharmacy: true,
    durationMonths: 3,
    billingCycle: "3 Months",
    price: 2499,
    maxBranches: 5,
    dailyAppointmentLimit: 100,
    benefits: ["Lab + Pharmacy"],
    isActive: false,
    version: 3,
    updatedAt: "2026-12-30T12:00:00Z",
  },
];

describe("SuperAdmin Saved Plans Edit & Delete UI", () => {
  jest.setTimeout(20000);

  beforeEach(() => {
    jest.restoreAllMocks();
    jest.spyOn(superAdminApi, "fetchAdmins").mockResolvedValue([]);
    jest.spyOn(subscriptionFlow, "fetchAdminSubscriptions").mockResolvedValue([]);
    jest.spyOn(subscriptionFlow, "fetchSubscriptionRequests").mockResolvedValue([]);
    jest.spyOn(subscriptionFlow, "fetchPendingSubscriptionPayments").mockResolvedValue([]);
    jest.spyOn(subscriptionFlow, "fetchAdminDemoPurchases").mockResolvedValue([]);
  });

  const renderPage = () =>
    render(
      <ToastProvider>
        <Subscriptions />
      </ToastProvider>
    );

  test("renders Actions column after Status and populates Edit modal with selected plan data", async () => {
    const initialPlans = buildSamplePlans();
    jest.spyOn(subscriptionFlow, "fetchAdminSubscriptionPlans").mockResolvedValue(initialPlans);

    renderPage();

    await waitFor(() => {
      expect(screen.getByText("Basic - Without Lab - Without Pharmacy - Monthly")).toBeInTheDocument();
    });

    const statusHeader = screen.getByText("Status");
    const actionsHeader = screen.getByText("Actions");
    expect(statusHeader).toBeInTheDocument();
    expect(actionsHeader).toBeInTheDocument();
    expect(
      statusHeader.compareDocumentPosition(actionsHeader) & Node.DOCUMENT_POSITION_FOLLOWING
    ).toBeTruthy();

    const editBtn = screen.getByRole("button", {
      name: "Edit Super - With Lab - With Pharmacy - 3 Months",
    });
    fireEvent.click(editBtn);

    const dialog = screen.getByRole("dialog", { name: "Edit Subscription Plan" });
    expect(within(dialog).getByLabelText("Plan Name")).toHaveValue(
      "Super - With Lab - With Pharmacy - 3 Months"
    );
    expect(within(dialog).getByLabelText("Plan Type")).toHaveValue("Super");
    expect(within(dialog).getByLabelText("Lab Access")).toHaveValue("true");
    expect(within(dialog).getByLabelText("Pharmacy Access")).toHaveValue("true");
    expect(within(dialog).getByLabelText("Billing Cycle")).toHaveValue("3");
    expect(within(dialog).getByLabelText("Price (INR)")).toHaveValue(2499);
    expect(within(dialog).getByLabelText("Number of Branches")).toHaveValue(5);
    expect(within(dialog).getByLabelText("Daily Appointment Limit")).toHaveValue(100);
    expect(within(dialog).getByLabelText("Status")).toHaveValue("false");
    expect(within(dialog).getByLabelText("Benefits (one per line)")).toHaveValue("Lab + Pharmacy");
  });

  test("validates Edit inputs, prevents duplicate submissions, calls API, and refreshes Saved Plans", async () => {
    const initialPlans = buildSamplePlans();
    const updatedPlan = {
      ...initialPlans[0],
      name: "Basic Growth Monthly",
      price: 799,
      maxBranches: 4,
      includesLab: true,
      benefits: ["Lab Included", "Priority Support"],
      isActive: false,
      version: 2,
    };

    const fetchPlansSpy = jest
      .spyOn(subscriptionFlow, "fetchAdminSubscriptionPlans")
      .mockResolvedValueOnce(initialPlans)
      .mockResolvedValueOnce([updatedPlan, initialPlans[1]]);

    let resolveSave;
    const updateSpy = jest
      .spyOn(subscriptionFlow, "updateAdminSubscriptionPlan")
      .mockImplementation(
        () =>
          new Promise((resolve) => {
            resolveSave = resolve;
          })
      );

    renderPage();

    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Edit Basic - Without Lab - Without Pharmacy - Monthly" })).toBeInTheDocument();
    });

    fireEvent.click(
      screen.getByRole("button", { name: "Edit Basic - Without Lab - Without Pharmacy - Monthly" })
    );

    const dialog = screen.getByRole("dialog", { name: "Edit Subscription Plan" });

    // Invalid price triggers inline alert without calling API.
    fireEvent.change(within(dialog).getByLabelText("Price (INR)"), { target: { value: "0" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Save Changes" }));
    expect(within(dialog).getByRole("alert")).toHaveTextContent("Price must be between 0.01 and 999999999.");
    expect(updateSpy).not.toHaveBeenCalled();

    // Enter valid changes across supported fields.
    fireEvent.change(within(dialog).getByLabelText("Plan Name"), { target: { value: "Basic Growth Monthly" } });
    fireEvent.change(within(dialog).getByLabelText("Lab Access"), { target: { value: "true" } });
    fireEvent.change(within(dialog).getByLabelText("Price (INR)"), { target: { value: "799" } });
    fireEvent.change(within(dialog).getByLabelText("Number of Branches"), { target: { value: "4" } });
    fireEvent.change(within(dialog).getByLabelText("Status"), { target: { value: "false" } });
    fireEvent.change(within(dialog).getByLabelText("Benefits (one per line)"), {
      target: { value: "Lab Included\nPriority Support" },
    });

    fireEvent.click(within(dialog).getByRole("button", { name: "Save Changes" }));

    // In-flight state disables button to prevent duplicate submissions.
    await waitFor(() => {
      expect(within(dialog).getByRole("button", { name: "Saving Changes..." })).toBeDisabled();
    });
    fireEvent.click(within(dialog).getByRole("button", { name: "Saving Changes..." }));
    expect(updateSpy).toHaveBeenCalledTimes(1);
    expect(updateSpy).toHaveBeenCalledWith(
      11,
      expect.objectContaining({
        name: "Basic Growth Monthly",
        includesLab: true,
        price: 799,
        maxBranches: 4,
        isActive: false,
        version: 1,
      })
    );

    await act(async () => {
      resolveSave(updatedPlan);
    });

    await waitFor(() => {
      expect(screen.queryByRole("dialog", { name: "Edit Subscription Plan" })).not.toBeInTheDocument();
    });
    expect(fetchPlansSpy).toHaveBeenCalledTimes(2);
    expect(screen.getByText("Basic Growth Monthly")).toBeInTheDocument();
  });

  test("shows confirmation dialog with required copy and plan name before Delete, and handles dependency errors", async () => {
    const initialPlans = buildSamplePlans();
    jest
      .spyOn(subscriptionFlow, "fetchAdminSubscriptionPlans")
      .mockResolvedValueOnce(initialPlans)
      .mockResolvedValueOnce([initialPlans[0]]);

    const deleteSpy = jest
      .spyOn(subscriptionFlow, "deleteAdminSubscriptionPlan")
      .mockRejectedValueOnce(
        new Error("Cannot delete subscription plan because it is referenced by 2 active subscription(s).")
      )
      .mockResolvedValueOnce({ deletedId: 12, message: "Subscription plan deleted successfully." });

    renderPage();

    await waitFor(() => {
      expect(
        screen.getByRole("button", { name: "Delete Super - With Lab - With Pharmacy - 3 Months" })
      ).toBeInTheDocument();
    });

    fireEvent.click(
      screen.getByRole("button", { name: "Delete Super - With Lab - With Pharmacy - 3 Months" })
    );

    const dialog = screen.getByRole("dialog", { name: "Delete Subscription Plan" });
    expect(within(dialog).getByText("Are you sure you want to delete this subscription plan?")).toBeInTheDocument();
    expect(within(dialog).getByText("Super - With Lab - With Pharmacy - 3 Months")).toBeInTheDocument();

    // Cancel must not call Delete API.
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(deleteSpy).not.toHaveBeenCalled();
    expect(screen.queryByRole("dialog", { name: "Delete Subscription Plan" })).not.toBeInTheDocument();

    // Re-open Delete and simulate backend dependency restriction error.
    fireEvent.click(
      screen.getByRole("button", { name: "Delete Super - With Lab - With Pharmacy - 3 Months" })
    );
    const reopened = screen.getByRole("dialog", { name: "Delete Subscription Plan" });
    fireEvent.click(within(reopened).getByRole("button", { name: "Delete Plan" }));

    await waitFor(() => {
      expect(within(reopened).getByRole("alert")).toHaveTextContent(
        "Cannot delete subscription plan because it is referenced by 2 active subscription(s)."
      );
    });

    // Confirm second attempt succeeds and refreshes Saved Plans list.
    fireEvent.click(within(reopened).getByRole("button", { name: "Delete Plan" }));

    await waitFor(() => {
      expect(screen.queryByRole("dialog", { name: "Delete Subscription Plan" })).not.toBeInTheDocument();
    });
    expect(deleteSpy).toHaveBeenCalledTimes(2);
    expect(deleteSpy).toHaveBeenLastCalledWith(12, { version: 3 });
    expect(screen.queryByText("Super - With Lab - With Pharmacy - 3 Months")).not.toBeInTheDocument();
  });
});
