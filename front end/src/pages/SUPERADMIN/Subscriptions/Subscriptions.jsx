import React, { useCallback, useEffect, useMemo, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Building2, Eye, IndianRupee, Pencil, RefreshCw, ShieldCheck, Trash2, X } from "lucide-react";
import Header from "../../../components/superadmin/Header";
import DataTable from "../../../components/superadmin/DataTable";
import SearchFilter from "../../../components/superadmin/SearchFilter";
import PaymentAdministration from "../../../components/payments/PaymentAdministration";
import { useToast } from "../../../components/ToastProvider";
import { formatIndianCurrency } from "../../../utils/format";
import { fetchAdmins } from "../superAdminApi";
import { useAppBranding } from "../../../config/appBranding";
import {
  formatPurchasedModules,
  createAdminSubscriptionPlan,
  updateAdminSubscriptionPlanPrice,
  updateAdminSubscriptionPlan,
  deleteAdminSubscriptionPlan,
  assignSubscriptionToClinic,
  fetchAdminSubscriptions,
  fetchAdminSubscriptionPlans,
  fetchAdminDemoPurchases,
  fetchPendingSubscriptionPayments,
  fetchSubscriptionPaymentStatus,
  fetchSubscriptionRequest,
  fetchSubscriptionRequests,
  BILLING_CYCLES,
  SUBSCRIPTION_PLAN_TYPES,
  getBillingCycle,
} from "../../../utils/subscriptionFlow";

const readAttemptField = (attempt, ...keys) =>
  keys.map((key) => attempt?.[key]).find((value) => value !== undefined && value !== null && value !== "") || "";

const getAdminRows = (admins = [], users = []) => {
  const rows = new Map();
  [...admins, ...users].forEach((row) => {
    const role = String(row.role || row.type || row.raw?.role || row.raw?.type || "").toLowerCase();
    if (role && !role.includes("admin")) return;
    const email = String(row.email || row.raw?.email || "").toLowerCase();
    if (!email) return;
    rows.set(email, {
      id: row.id || row.raw?.id || email,
      name: row.name || row.fullName || row.raw?.name || row.raw?.fullName || "Admin",
      email,
      assignedClinic: row.assignedClinic || row.clinic || row.clinicName || row.raw?.clinicName || row.raw?.hospitalName || "Clinic pending",
      hospitalId: row.hospitalId || row.clinicId || row.assignedClinicId || row.raw?.hospitalId || row.raw?.clinicId || row.raw?.assignedClinicId || "",
      phone: row.phone || row.mobileNumber || row.raw?.phone || row.raw?.mobileNumber || "-",
      status: row.status || "Active",
    });
  });
  return Array.from(rows.values());
};

function Subscriptions() {
  const { appName } = useAppBranding();
  const [searchParams, setSearchParams] = useSearchParams();
  const showPayments = searchParams.get("tab") === "payments";
  const changeSection = (payments) => setSearchParams((current) => {
    const next = new URLSearchParams(current);
    if (payments) next.set("tab", "payments");
    else next.delete("tab");
    return next;
  });
  const toast = useToast();
  const [admins, setAdmins] = useState([]);
  const [plans, setPlans] = useState([]);
  const [subscriptions, setSubscriptions] = useState([]);
  const [demoPurchases, setDemoPurchases] = useState([]);
  const [pendingPayments, setPendingPayments] = useState([]);
  const [subscriptionRequests, setSubscriptionRequests] = useState([]);
  const [selectedRequest, setSelectedRequest] = useState(null);
  const [requestDetails, setRequestDetails] = useState(null);
  const [requestDetailsLoading, setRequestDetailsLoading] = useState(false);
  const [requestDetailsError, setRequestDetailsError] = useState("");
  const [checkingPaymentId, setCheckingPaymentId] = useState("");
  const [selectedEmail, setSelectedEmail] = useState("");
  const [form, setForm] = useState({ planId: "", months: "1", includesLab: "true" });
  const [pricing, setPricing] = useState({ planType: "Basic", includesLab: "false", includesPharmacy: "false", months: "1", price: "", maxBranches: "", dailyAppointmentLimit: "", benefits: "" });
  const [typeLimits, setTypeLimits] = useState({});
  const [savingType, setSavingType] = useState("");
  const [savingPlan, setSavingPlan] = useState(false);
  const [search, setSearch] = useState("");
  const [status, setStatus] = useState("All");
  const [loading, setLoading] = useState(true);
  const [requestsLoading, setRequestsLoading] = useState(true);
  const [requestsError, setRequestsError] = useState("");
  const [paymentsLoading, setPaymentsLoading] = useState(true);
  const [paymentsError, setPaymentsError] = useState("");
  const [demoPurchasesLoading, setDemoPurchasesLoading] = useState(true);
  const [demoPurchasesError, setDemoPurchasesError] = useState("");
  const [saving, setSaving] = useState(false);
  const [editingPlan, setEditingPlan] = useState(null);
  const [editForm, setEditForm] = useState(null);
  const [editSubmitting, setEditSubmitting] = useState(false);
  const [editError, setEditError] = useState("");
  const [deletingPlanTarget, setDeletingPlanTarget] = useState(null);
  const [deletingPlan, setDeletingPlan] = useState(false);
  const [deleteError, setDeleteError] = useState("");
  const [error, setError] = useState("");
  const notifyError = (value) => { setError(value); toast.error(value); };

  const openEditPlanModal = (plan) => {
    if (!plan || saving || editSubmitting || deletingPlan) return;
    setEditError("");
    setEditingPlan(plan);
    setEditForm({
      name: plan.name || "",
      planType: plan.planType || "Basic",
      includesLab: plan.includesLab ? "true" : "false",
      includesPharmacy: plan.includesPharmacy ? "true" : "false",
      months: String(plan.durationMonths || 1),
      price: plan.price != null ? String(plan.price) : "",
      maxBranches: plan.maxBranches != null ? String(plan.maxBranches) : "1",
      dailyAppointmentLimit: plan.dailyAppointmentLimit != null ? String(plan.dailyAppointmentLimit) : "20",
      benefits: Array.isArray(plan.benefits) ? plan.benefits.join("\n") : "",
      isActive: plan.isActive !== false ? "true" : "false",
      version: plan.version ?? null,
      updatedAt: plan.updatedAt ?? null,
    });
  };

  const closeEditPlanModal = () => {
    if (editSubmitting) return;
    setEditingPlan(null);
    setEditForm(null);
    setEditError("");
  };

  const handleSaveEditedPlan = async (event) => {
    event.preventDefault();
    if (!editingPlan || !editForm || editSubmitting) return;
    setEditError("");
    setError("");

    const trimmedName = String(editForm.name || "").trim();
    const numericPrice = Number(editForm.price);
    const maxBranches = Number(editForm.maxBranches);
    const dailyAppointmentLimit = Number(editForm.dailyAppointmentLimit);
    const durationMonths = Number(editForm.months);

    if (!trimmedName || trimmedName.length > 120) {
      setEditError("Plan name is required (maximum 120 characters).");
      return;
    }
    if (!SUBSCRIPTION_PLAN_TYPES.includes(editForm.planType)) {
      setEditError("Select a valid plan type.");
      return;
    }
    if (!BILLING_CYCLES.some((cycle) => cycle.months === durationMonths)) {
      setEditError("Select a valid billing cycle.");
      return;
    }
    const isFreeEditPlan = editForm.planType === "Free";
    if (!Number.isFinite(numericPrice) || numericPrice < 0 || numericPrice > 999999999) {
      setEditError("Enter a valid non-negative price.");
      return;
    }
    if (isFreeEditPlan && numericPrice !== 0) {
      setEditError("Free plans must have a price of 0.00.");
      return;
    }
    if (!isFreeEditPlan && numericPrice < 0.01) {
      setEditError("Price must be between 0.01 and 999999999.");
      return;
    }
    if (Math.abs(numericPrice * 100 - Math.round(numericPrice * 100)) > 1e-6) {
      setEditError("Price may have at most 2 decimal places.");
      return;
    }
    if (!Number.isSafeInteger(maxBranches) || maxBranches < 1 || maxBranches > 10000) {
      setEditError("Number of branches must be a whole number between 1 and 10000.");
      return;
    }
    if (!Number.isSafeInteger(dailyAppointmentLimit) || dailyAppointmentLimit < 1 || dailyAppointmentLimit > 1000000) {
      setEditError("Daily appointment limit must be a whole number between 1 and 1000000.");
      return;
    }

    setEditSubmitting(true);
    try {
      const updated = await updateAdminSubscriptionPlan(editingPlan.id, {
        name: trimmedName,
        planType: editForm.planType,
        includesCms: true,
        includesLab: editForm.includesLab === "true",
        includesPharmacy: editForm.includesPharmacy === "true",
        durationMonths,
        price: numericPrice,
        maxBranches,
        dailyAppointmentLimit,
        benefits: editForm.benefits,
        isActive: editForm.isActive === "true",
        version: editForm.version,
        updatedAt: editForm.updatedAt,
      });

      const refreshed = await fetchAdminSubscriptionPlans();
      setPlans(refreshed);
      setEditingPlan(null);
      setEditForm(null);
      toast.success((updated?.name || trimmedName) + " plan updated successfully.");
      try {
        setSubscriptions(await fetchAdminSubscriptions());
      } catch (failure) {
        notifyError("Plan updated, but subscriptions could not be refreshed: " + failure.message);
      }
    } catch (failure) {
      const msg = failure.message || "Unable to update subscription plan.";
      setEditError(msg);
      notifyError(msg);
    } finally {
      setEditSubmitting(false);
    }
  };

  const openDeletePlanModal = (plan) => {
    if (!plan || saving || editSubmitting || deletingPlan) return;
    setDeleteError("");
    setDeletingPlanTarget(plan);
  };

  const closeDeletePlanModal = () => {
    if (deletingPlan) return;
    setDeletingPlanTarget(null);
    setDeleteError("");
  };

  const handleConfirmDeletePlan = async () => {
    if (!deletingPlanTarget || deletingPlan) return;
    setDeletingPlan(true);
    setDeleteError("");
    setError("");
    try {
      const deletedName = deletingPlanTarget.name;
      await deleteAdminSubscriptionPlan(deletingPlanTarget.id, {
        version: deletingPlanTarget.version,
      });
      const refreshed = await fetchAdminSubscriptionPlans();
      setPlans(refreshed);
      setDeletingPlanTarget(null);
      toast.success((deletedName || "Subscription plan") + " deleted successfully.");
    } catch (failure) {
      const msg = failure.message || "Unable to delete subscription plan.";
      setDeleteError(msg);
      notifyError(msg);
    } finally {
      setDeletingPlan(false);
    }
  };
  const loadSubscriptionRequests = useCallback(async () => {
    setRequestsLoading(true);
    setRequestsError("");
    try {
      setSubscriptionRequests(await fetchSubscriptionRequests());
    } catch (requestError) {
      setSubscriptionRequests([]);
      setRequestsError(requestError.message || "Unable to load subscription requests.");
    } finally {
      setRequestsLoading(false);
    }
  }, []);
  const loadPendingPayments = useCallback(async () => {
    setPaymentsLoading(true);
    setPaymentsError("");
    try {
      setPendingPayments(await fetchPendingSubscriptionPayments());
    } catch (requestError) {
      setPendingPayments([]);
      setPaymentsError(requestError.message || "Unable to load pending subscription payments.");
    } finally {
      setPaymentsLoading(false);
    }
  }, []);
  const loadDemoPurchases = useCallback(async () => {
    setDemoPurchasesLoading(true);
    setDemoPurchasesError("");
    try {
      setDemoPurchases(await fetchAdminDemoPurchases());
    } catch (requestError) {
      setDemoPurchases([]);
      setDemoPurchasesError(requestError.message || "Unable to load demo purchase records.");
    } finally {
      setDemoPurchasesLoading(false);
    }
  }, []);
  const openRequestDetails = async (request) => {
    setSelectedRequest(request);
    setRequestDetails(null);
    setRequestDetailsError("");
    setRequestDetailsLoading(true);
    try {
      const details = await fetchSubscriptionRequest(request.id);
      setRequestDetails(details);
    } catch (requestError) {
      setRequestDetailsError(requestError.message || "Unable to load subscription request details.");
    } finally {
      setRequestDetailsLoading(false);
    }
  };
  const closeRequestDetails = () => {
    setSelectedRequest(null);
    setRequestDetails(null);
    setRequestDetailsError("");
  };
  const checkPendingPayment = async (payment) => {
    if (!payment.id || checkingPaymentId) return;
    setCheckingPaymentId(String(payment.id));
    setPaymentsError("");
    try {
      const result = await fetchSubscriptionPaymentStatus(payment.id);
      const status = result?.paymentStatus ?? result?.PaymentStatus ?? result?.purchaseStatus ?? result?.PurchaseStatus ?? result?.purchase?.paymentStatus ?? result?.Purchase?.PaymentStatus ?? result?.purchase?.status ?? result?.Purchase?.Status ?? result?.payment?.status ?? result?.Payment?.Status ?? result?.status ?? result?.Status ?? result?.data?.paymentStatus ?? result?.data?.PaymentStatus ?? result?.data?.status ?? result?.data?.Status ?? payment.paymentStatus;
      setPendingPayments((current) => current.map((row) => String(row.id) === String(payment.id) ? { ...row, paymentStatus: status, status, paymentStatusResponse: result } : row));
    } catch (requestError) {
      setPaymentsError(requestError.message || `Unable to check payment status for purchase ${payment.id}.`);
    } finally {
      setCheckingPaymentId("");
    }
  };
  useEffect(() => {
    if (showPayments) return;
    loadSubscriptionRequests();
  }, [showPayments, loadSubscriptionRequests]);
  useEffect(() => {
    if (showPayments) return;
    loadPendingPayments();
  }, [showPayments, loadPendingPayments]);
  useEffect(() => {
    if (showPayments) return;
    loadDemoPurchases();
  }, [showPayments, loadDemoPurchases]);
  useEffect(() => {
    setTypeLimits(Object.fromEntries(SUBSCRIPTION_PLAN_TYPES.map(type => {
      const values = [...new Set(plans.filter(plan => plan.planType === type).map(plan => plan.dailyAppointmentLimit))];
      return [type, values.length === 1 && values[0] != null ? String(values[0]) : ""];
    })));
  }, [plans]);
  const saveTypeLimit = async (event, type) => {
    event.preventDefault();
    if (savingType || savingPlan) return;
    const limit = Number(typeLimits[type]);
    if (!Number.isSafeInteger(limit) || limit < 1) { notifyError("Enter a positive whole number for the appointment limit."); return; }
    const matching = plans.filter(plan => plan.planType === type);
    if (!matching.length) { notifyError("Create a " + type + " pricing plan first, then save its appointment limit."); return; }
    setSavingType(type); setError("");
    try {
      const results = await Promise.allSettled(matching.map(plan => updateAdminSubscriptionPlan(plan.id, { ...plan, dailyAppointmentLimit: limit })));
      const refreshed = await fetchAdminSubscriptionPlans();
      setPlans(refreshed);
      const failed = results.find(result => result.status === "rejected");
      if (failed) throw new Error("Some plan options could not be updated: " + failed.reason.message + ". Review the table and retry.");
      if (refreshed.filter(plan => plan.planType === type).some(plan => plan.dailyAppointmentLimit !== limit)) throw new Error("The backend did not save the appointment limit for every " + type + " option.");
      toast.success(type + " appointment limit saved for all billing cycles and module options.");
    } catch (failure) { notifyError(failure.message || "Unable to save appointment limit."); }
    finally { setSavingType(""); }
  };
  const matchesSelectedCombination = (plan) =>
    plan.planType === pricing.planType &&
    plan.includesCms === true &&
    plan.includesLab === (pricing.includesLab === "true") &&
    plan.includesPharmacy === (pricing.includesPharmacy === "true") &&
    plan.durationMonths === Number(pricing.months);
  const pricingPlan = [...plans].reverse().find(matchesSelectedCombination);
  useEffect(() => {
    setPricing((current) => ({ ...current, price: pricingPlan ? String(pricingPlan.price) : current.planType === "Free" ? "0" : "", maxBranches: pricingPlan?.maxBranches ?? "", dailyAppointmentLimit: pricingPlan?.dailyAppointmentLimit ?? "", benefits: (pricingPlan?.benefits || []).join("\n") }));
  }, [pricingPlan, pricing.planType, pricing.includesLab, pricing.includesPharmacy, pricing.months]);

  useEffect(() => {
    if (showPayments) return;
    let active = true;
    const load = async () => {
      setLoading(true);
      setError("");
      const [adminsResult, plansResult, subscriptionsResult] = await Promise.allSettled([
        fetchAdmins(),
        fetchAdminSubscriptionPlans(),
        fetchAdminSubscriptions(),
      ]);
      if (!active) return;

      const nextAdmins = getAdminRows(adminsResult.value || []);
      const nextPlans = plansResult.status === "fulfilled" && plansResult.value?.length ? plansResult.value : [];
      const nextSubscriptions = subscriptionsResult.status === "fulfilled" ? subscriptionsResult.value : [];
      setAdmins(nextAdmins);
      setPlans(nextPlans);
      setSubscriptions(nextSubscriptions);
      setSelectedEmail(nextAdmins[0]?.email || "");
      setForm((current) => ({
        ...current,
        planId: nextPlans[0]?.id || current.planId,
        months: String(nextPlans[0]?.durationMonths || current.months),
        includesLab: String(nextPlans[0]?.includesLab ?? true),
      }));
      const failure = [plansResult, subscriptionsResult, adminsResult].find((result) => result.status === "rejected");
      if (failure) {
        notifyError(failure.reason?.message || "Unable to load backend subscription data.");
      }
      setLoading(false);
    };
    load();
    return () => {
      active = false;
    };
  }, [showPayments]);

  const selectedAdmin = admins.find((admin) => admin.email === selectedEmail) || admins[0] || {};
  const selectedPlan = plans.find((plan) => plan.isActive && String(plan.id) === String(form.planId)) || {};
  const assignmentPlans = plans.filter((plan) => plan.isActive && plan.includesLab === (form.includesLab === "true") && plan.durationMonths === Number(form.months));
  const selectAssignment = (changes) => {
    const next = { ...form, ...changes };
    const plan = [...plans].reverse().find((item) => item.isActive && item.includesLab === (next.includesLab === "true") && item.durationMonths === Number(next.months));
    setForm({ ...next, planId: plan?.id || "", paidAmount: "", paymentReference: "", paymentDate: "" });
  };
  const amount = Number(selectedPlan.price || 0);
  const savePricing = async (event) => {
    event.preventDefault();
    setSavingPlan(true); setError("");
    try {
      const typePlans = plans.filter(plan => plan.planType === pricing.planType);
      const savedLimits = [...new Set(typePlans.map(plan => plan.dailyAppointmentLimit))];
      const rawLimit = typePlans.length
        ? (savedLimits.length === 1 ? savedLimits[0] : null)
        : Number(typeLimits[pricing.planType] || pricing.dailyAppointmentLimit);
      const appointmentLimit = rawLimit;
      if (!Number.isSafeInteger(appointmentLimit) || appointmentLimit < 1) throw new Error("Enter a valid daily appointment limit for " + pricing.planType + " in Plan Type Benefits (or Plan Pricing) before saving.");
      const includesLab = pricing.includesLab === "true";
      const includesPharmacy = pricing.includesPharmacy === "true";
      const durationMonths = Number(pricing.months);
      const numericPrice = Number(pricing.price);
      if (pricing.planType === "Free") {
        if (!Number.isFinite(numericPrice) || numericPrice !== 0) {
          throw new Error("Free subscription plans must have a price of 0.00.");
        }
      } else if (!Number.isFinite(numericPrice) || numericPrice < 0.01) {
        throw new Error("Paid subscription plans must have a price of at least 0.01.");
      }
      const cycle = getBillingCycle(durationMonths);
      const labLabel = includesLab ? "With Lab" : "Without Lab";
      const pharmacyLabel = includesPharmacy ? "With Pharmacy" : "Without Pharmacy";
      const planName = pricing.planType + " - " + labLabel + " - " + pharmacyLabel + " - " + cycle;
      const plan = { maxBranches: pricing.maxBranches, dailyAppointmentLimit: appointmentLimit, benefits: pricing.benefits, name: planName, planType: pricing.planType, durationMonths, includesLab, includesPharmacy, price: Number(numericPrice.toFixed(2)), isActive: true };
      let saved;
      let existingPlan = pricingPlan;
      if (existingPlan?.id) {
        saved = await updateAdminSubscriptionPlan(existingPlan.id, {
          ...plan,
          isActive: existingPlan.isActive,
          version: existingPlan.version,
          updatedAt: existingPlan.updatedAt,
        });
      } else {
        saved = await createAdminSubscriptionPlan(plan);
      }
      const refreshed = await fetchAdminSubscriptionPlans();
      setPlans(refreshed);
      const persisted = [...refreshed].reverse().find((item) =>
        item.planType === pricing.planType &&
        item.includesCms === true &&
        item.includesLab === includesLab &&
        item.includesPharmacy === (pricing.includesPharmacy === "true") &&
        item.durationMonths === durationMonths &&
        Number(item.price) === Number(pricing.price) &&
        (!saved?.id || String(item.id) === String(saved.id))
      );
      if (persisted && (persisted.maxBranches !== Number(pricing.maxBranches) || persisted.dailyAppointmentLimit !== Number(plan.dailyAppointmentLimit) || JSON.stringify(persisted.benefits) !== JSON.stringify([...new Set(pricing.benefits.split(/\r?\n/).map(value => value.trim()).filter(Boolean))]))) throw new Error("The backend did not return the saved limits and benefits. Verify that the plan API supports these fields.");
      if (!persisted) throw new Error("The plan was submitted, but the saved price was not returned by the backend.");
      setForm({ planId: persisted.id, months: String(durationMonths), includesLab: String(includesLab) });
      toast.success((existingPlan ? persisted.name || planName : planName) + (existingPlan ? " plan updated." : " plan saved."));
      try { setSubscriptions(await fetchAdminSubscriptions()); }
      catch (failure) { notifyError("Plan saved, but subscriptions could not be refreshed: " + failure.message); }
    } catch (failure) { notifyError(failure.message || "Unable to save plan."); }
    finally { setSavingPlan(false); }
  };

  const filteredRows = useMemo(() => {
    const query = search.trim().toLowerCase();
    return subscriptions.filter((row) => {
      const matchesSearch = [row.adminName, row.adminEmail, row.clinicName, row.planName, row.billingCycle, row.subscriptionType, row.paymentReference]
        .some((value) => String(value || "").toLowerCase().includes(query));
      const matchesStatus = status === "All" || row.status === status;
      return matchesSearch && matchesStatus;
    });
  }, [subscriptions, search, status]);

  const totalRevenue = filteredRows.reduce((sum, row) => sum + Number(row.amount || 0), 0);
  const saveSubscription = async (event) => {
    event.preventDefault();
    setError("");
    if (!selectedAdmin.email) { notifyError("Select an admin."); return; }
    if (!selectedPlan.id) {
      notifyError("Save a plan for the selected subscription type and billing cycle first.");
      return;
    }
    if (!selectedAdmin.hospitalId) {
      notifyError("This Admin has no clinic yet. Admin must create clinic and re-login before subscription assignment.");
      return;
    }
    const paidAmount = Number(form.paidAmount || 0);
    if (!Number.isFinite(paidAmount) || paidAmount < 0 || paidAmount > amount) {
      notifyError("Paid amount must be between zero and the saved plan amount.");
      return;
    }

    setSaving(true);
    try {
      await assignSubscriptionToClinic({
        hospitalId: selectedAdmin.hospitalId,
        subscriptionPlanId: selectedPlan.id,
        startDate: new Date().toISOString().slice(0, 10),
        paidAmount,
        paymentReference: paidAmount > 0 ? form.paymentReference : "",
        paymentDate: paidAmount > 0 ? form.paymentDate : "",
      });
      setSubscriptions(await fetchAdminSubscriptions());
      toast.success(selectedPlan.name + " assigned to " + selectedAdmin.name + ". Amount " + formatIndianCurrency(amount) + ".");
    } catch (requestError) {
      notifyError(requestError.message || "Unable to assign subscription.");
    } finally {
      setSaving(false);
    }
  };

  const columns = [
    { key: "adminName", label: "Admin", width: "minmax(150px, 1fr)" },
    { key: "clinicName", label: "Clinic", width: "minmax(150px, 1fr)", render: (row) => row.clinicName || "Clinic pending" },
    { key: "planName", label: "Plan", width: "105px" },
    { key: "subscriptionType", label: "Type", width: "150px" },
    { key: "billingCycle", label: "Billing Cycle", width: "120px" },
    { key: "amount", label: "Plan Amount", width: "120px", render: (row) => row.amount == null ? "-" : formatIndianCurrency(row.amount) },
    { key: "paidAmount", label: "Paid Amount", width: "120px", render: (row) => row.paidAmount == null ? "-" : formatIndianCurrency(row.paidAmount) },
    { key: "paymentStatus", label: "Payment", width: "110px", render: (row) => row.paymentStatus || "-" },
    { key: "startDate", label: "Start Date", width: "120px" },
    { key: "renewalDate", label: "Renewal", width: "120px" },
    { key: "status", label: "Status", width: "95px", render: (row) => <span className="sa-badge is-active">{row.status}</span> },
  ];

  return (
    <div className="sa-subscriptions-page">
      <Header title="Subscriptions & Renewals" />
      <nav className="payment-workspace-tabs" aria-label="Subscription sections">
        <button type="button" aria-pressed={!showPayments} onClick={() => changeSection(false)}>Plans &amp; subscriptions</button>
        <button type="button" aria-pressed={showPayments} onClick={() => changeSection(true)}>{appName} subscription payments</button>
      </nav>
      {showPayments ? <PaymentAdministration scope="cms" canEdit /> : <>
      {error ? <div className="sa-state sa-state--error" role="alert">{error}</div> : null}
      <div className="sa-subscription-kpis">
        <div className="sa-subscription-kpi is-green"><IndianRupee size={20} /><div><b>{formatIndianCurrency(totalRevenue)}</b><span>Subscription value</span></div></div>
        <div className="sa-subscription-kpi is-blue"><ShieldCheck size={20} /><div><b>{subscriptions.length}</b><span>Assigned subscriptions</span></div></div>
        <div className="sa-subscription-kpi is-amber"><RefreshCw size={20} /><div><b>{filteredRows.filter((row) => row.status === "Active").length}</b><span>Active renewals</span></div></div>
      </div>
      <section className="sa-subscription-panel">
        <h3>Plan Type Benefits</h3>
        <p>Set one daily appointment limit for each plan type. Saving updates all its billing cycles and lab/pharmacy options in the backend.</p>
        <table className="sa-table sa-plan-benefits-table" style={{ width: "100%" }}>
          <thead><tr><th scope="col">Plan type</th><th scope="col">Billing Cycle</th><th scope="col">Appointments per day</th><th data-column-kind="center" scope="col">Action</th></tr></thead>
          <tbody>{SUBSCRIPTION_PLAN_TYPES.map(type => {
            const matching = plans.filter(plan => plan.planType === type);
            const limits = [...new Set(matching.map(plan => plan.dailyAppointmentLimit))];
            return <tr key={type}><td>{type}</td><td>{[...new Set(matching.map(plan => plan.billingCycle).filter(Boolean))].join(", ") || "—"}</td><td><form id={"limit-" + type} onSubmit={event => saveTypeLimit(event, type)}><input aria-label={type + " daily appointment limit"} type="number" required min="1" step="1" value={typeLimits[type] ?? ""} disabled={loading || Boolean(savingType) || savingPlan} onChange={event => setTypeLimits(current => ({ ...current, [type]: event.target.value }))} />{limits.length > 1 ? <small> Existing options have different limits. Save to apply one limit.</small> : null}</form></td><td><button type="submit" form={"limit-" + type} className="sa-btn sa-btn-primary" disabled={loading || Boolean(savingType) || savingPlan || !matching.length}>{savingType === type ? "Saving..." : "Save limit"}</button></td></tr>;
          })}</tbody>
        </table>
      </section>
      <form className="sa-subscription-panel" onSubmit={savePricing} onInvalid={() => toast.error("Enter a valid price, branch limit, and daily appointment limit.")}>
        <h3>Plan Pricing</h3><p>Configure prices and module options here. Appointment limits are managed separately in Plan Type Benefits and apply to every option of that type.</p>
        <div className="sa-subscription-form-grid">
          <div className="sa-form-field"><label htmlFor="pricing-type">Plan type</label><select id="pricing-type" disabled={savingPlan} value={pricing.planType} onChange={(event) => { const nextType = event.target.value; setPricing({ ...pricing, planType: nextType, price: nextType === "Free" ? "0" : pricing.price }); }}>{SUBSCRIPTION_PLAN_TYPES.map((type) => <option key={type} value={type}>{type}</option>)}</select></div>
          <div className="sa-form-field"><label htmlFor="pricing-lab">Lab access</label><select id="pricing-lab" disabled={savingPlan} value={pricing.includesLab} onChange={(event) => setPricing({ ...pricing, includesLab: event.target.value })}><option value="false">Without Lab</option><option value="true">With Lab</option></select></div>
          <div className="sa-form-field"><label htmlFor="pricing-pharmacy">Pharmacy access</label><select id="pricing-pharmacy" disabled={savingPlan} value={pricing.includesPharmacy} onChange={(event) => setPricing({ ...pricing, includesPharmacy: event.target.value })}><option value="false">Without Pharmacy</option><option value="true">With Pharmacy</option></select></div>
          <div className="sa-form-field"><label htmlFor="pricing-cycle">Billing cycle</label><select id="pricing-cycle" disabled={savingPlan} value={pricing.months} onChange={(event) => setPricing({ ...pricing, months: event.target.value })}>{BILLING_CYCLES.map((cycle) => <option key={cycle.months} value={cycle.months}>{cycle.label}</option>)}</select></div>
          {[["maxBranches", "Maximum branches"]].map(([key, label]) => <div className="sa-form-field" key={key}><label htmlFor={key}>{label}</label><input id={key} type="number" min="1" step="1" required disabled={savingPlan} value={pricing[key]} onChange={(event) => setPricing({ ...pricing, [key]: event.target.value })} /></div>)}
          {!plans.some((plan) => plan.planType === pricing.planType) ? (
            <div className="sa-form-field">
              <label htmlFor="pricing-appointment-limit">Appointments per day</label>
              <input
                id="pricing-appointment-limit"
                type="number"
                min="1"
                step="1"
                disabled={savingPlan}
                value={typeLimits[pricing.planType] ?? pricing.dailyAppointmentLimit}
                onChange={(event) => {
                  const val = event.target.value;
                  setPricing({ ...pricing, dailyAppointmentLimit: val });
                  setTypeLimits((current) => ({ ...current, [pricing.planType]: val }));
                }}
              />
            </div>
          ) : null}
          <div className="sa-form-field"><label htmlFor="plan-benefits">Plan benefits (one per line)</label><textarea id="plan-benefits" rows={5} disabled={savingPlan} value={pricing.benefits} onChange={(event) => setPricing({ ...pricing, benefits: event.target.value })} /></div>
          <div className="sa-form-field"><label htmlFor="pricing-amount">{pricing.planType === "Free" ? "Price (INR — fixed ₹0 for Free)" : "Price"}</label><input id="pricing-amount" disabled={savingPlan} type="number" required min={pricing.planType === "Free" ? "0" : "0.01"} max={pricing.planType === "Free" ? "0" : undefined} step="0.01" value={pricing.planType === "Free" ? "0" : pricing.price} onChange={(event) => setPricing({ ...pricing, price: pricing.planType === "Free" ? "0" : event.target.value })} /></div>
        </div>
        <div className="sa-subscription-actions"><button className="sa-btn sa-btn-primary" disabled={loading || saving || savingPlan || Boolean(savingType)}>{savingPlan ? "Saving..." : pricingPlan ? "Update Plan" : "Save Plan"}</button></div>
      </form>
      <section className="sa-subscription-table-section">
        <h3>Saved Plans</h3>
        <div className="sa-subscription-table-scroll sa-subscription-table-scroll--plans">
          <DataTable columns={[
            { key: "name", label: "Plan", width: "minmax(185px, 1.3fr)" },
            { key: "planType", label: "Type", width: "85px" },
            { key: "includesLab", label: "Lab Access", width: "105px", render: (plan) => plan.includesLab ? "With Lab" : "Without Lab" },
            { key: "includesPharmacy", label: "Pharmacy Access", width: "130px", render: (plan) => plan.includesPharmacy ? "With Pharmacy" : "Without Pharmacy" },
            { key: "billingCycle", label: "Billing Cycle", width: "105px" },
            { key: "price", label: "Price", width: "90px", render: (plan) => formatIndianCurrency(plan.price) },
            { key: "maxBranches", label: "Branches", width: "85px", render: plan => plan.maxBranches ?? "Not configured" },
            { key: "benefits", label: "Benefits", width: "minmax(150px, 1fr)", render: plan => plan.benefits.length ? plan.benefits.join("; ") : "None" },
            { key: "isActive", label: "Status", width: "80px", render: (plan) => plan.isActive ? "Active" : "Inactive" },
            {
              key: "actions",
              label: "Actions",
              width: "100px",
              render: (plan) => (
                <div className="sa-plan-actions-cell">
                  <button
                    type="button"
                    className="sa-plan-action-btn"
                    title={`Edit ${plan.name}`}
                    aria-label={`Edit ${plan.name}`}
                    onClick={() => openEditPlanModal(plan)}
                    disabled={saving || editSubmitting || deletingPlan}
                  >
                    <Pencil size={15} />
                  </button>
                  <button
                    type="button"
                    className="sa-plan-action-btn sa-plan-action-btn--danger"
                    title={`Delete ${plan.name}`}
                    aria-label={`Delete ${plan.name}`}
                    onClick={() => openDeletePlanModal(plan)}
                    disabled={saving || editSubmitting || deletingPlan}
                  >
                    <Trash2 size={15} />
                  </button>
                </div>
              ),
            },
          ]} rows={plans} loading={loading} emptyMessage="No plans saved." className="sa-table--subscription-plans" />
        </div>
      </section>

      <form className="sa-subscription-designer" onSubmit={saveSubscription} onInvalid={() => toast.error("Enter valid payment details.")}>
        <section className="sa-subscription-panel">
          <div className="sa-subscription-panel-head"><h3>Plan assignment</h3><span>{selectedPlan.id ? formatIndianCurrency(amount) : "-"}</span></div>
          <div className="sa-subscription-form-grid">
            <div className="sa-form-field"><label>Admin</label><select value={selectedEmail} onChange={(event) => setSelectedEmail(event.target.value)}>{admins.map((admin) => <option key={admin.email} value={admin.email}>{admin.name} - {admin.email}</option>)}</select></div>
            <div className="sa-form-field"><label htmlFor="assignment-type">Subscription type</label><select id="assignment-type" disabled={saving} value={form.includesLab} onChange={(event) => selectAssignment({ includesLab: event.target.value })}><option value="true">With Lab</option><option value="false">Without Lab</option></select></div>
            <div className="sa-form-field"><label htmlFor="assignment-cycle">Billing cycle</label><select id="assignment-cycle" disabled={saving} value={form.months} onChange={(event) => selectAssignment({ months: event.target.value })}>{BILLING_CYCLES.map((cycle) => <option key={cycle.months} value={cycle.months}>{cycle.label}</option>)}</select></div>
            <div className="sa-form-field"><label htmlFor="assignment-plan">Plan</label><select id="assignment-plan" disabled={saving} value={form.planId} onChange={(event) => setForm({ ...form, planId: event.target.value })}><option value="">Select saved plan</option>{assignmentPlans.map((plan) => <option key={plan.id} value={plan.id}>{plan.name} - {formatIndianCurrency(plan.price)}</option>)}</select></div>
            <div className="sa-form-field"><label htmlFor="assignment-amount">Subscription amount</label><input id="assignment-amount" value={selectedPlan.id ? formatIndianCurrency(amount) : ""} readOnly /></div>
            <div className="sa-form-field"><label htmlFor="assignment-paid">Paid amount</label><input id="assignment-paid" type="number" min="0" max={amount} step="0.01" disabled={saving || !selectedPlan.id} value={form.paidAmount ?? ""} onChange={(event) => setForm({ ...form, paidAmount: event.target.value })} /></div>
            <div className="sa-form-field"><label htmlFor="assignment-reference">Payment reference</label><input id="assignment-reference" maxLength={200} disabled={saving || !Number(form.paidAmount)} value={form.paymentReference ?? ""} onChange={(event) => setForm({ ...form, paymentReference: event.target.value })} /></div>
            <div className="sa-form-field"><label htmlFor="assignment-payment-date">Payment date</label><input id="assignment-payment-date" type="date" max={new Date().toISOString().slice(0, 10)} disabled={saving || !Number(form.paidAmount)} value={form.paymentDate ?? ""} onChange={(event) => setForm({ ...form, paymentDate: event.target.value })} /></div>
          </div>

          <p>Manual assignment is unavailable. Admins can purchase or renew a plan from their account.</p>
          <div className="sa-subscription-actions"><button className="sa-btn sa-btn-primary" disabled>Assign / Renew Plan</button></div>
        </section>

        <aside className="sa-subscription-summary">
          <h3>Clinic data</h3>
          <div className="sa-subscription-admin-card"><Building2 size={20} /><div><b>{selectedAdmin.assignedClinic || "Clinic pending"}</b><span>{selectedAdmin.name || "Admin"}</span><small>{selectedAdmin.hospitalId ? `HospitalId: ${selectedAdmin.hospitalId}` : "Clinic must be created by Admin"}</small></div></div>
          <div className="sa-subscription-summary-grid">
            <span><b>{selectedPlan.id ? (selectedPlan.includesLab ? "With Lab" : "Without Lab") : "-"}</b><small>Subscription type</small></span>
            <span><b>{selectedPlan.id ? formatIndianCurrency(selectedPlan.price) : "-"}</b><small>Plan amount</small></span>
            <span><b>{selectedPlan.billingCycle || "-"}</b><small>Billing cycle</small></span>
            <span><b>{form.months}</b><small>Months</small></span>
          </div>
        </aside>
      </form>

      </>}

      {editingPlan && editForm ? (
        <div
          className="sa-modal-backdrop"
          role="presentation"
          onClick={(event) => {
            if (event.target === event.currentTarget) closeEditPlanModal();
          }}
        >
          <div
            className="sa-modal sa-modal--plan-edit"
            role="dialog"
            aria-modal="true"
            aria-labelledby="edit-plan-modal-title"
          >
            <div className="sa-modal-header">
              <h2 id="edit-plan-modal-title">Edit Subscription Plan</h2>
              <button
                type="button"
                className="sa-modal-close"
                aria-label="Close edit plan modal"
                onClick={closeEditPlanModal}
                disabled={editSubmitting}
              >
                <X size={18} />
              </button>
            </div>
            <p className="sa-plan-modal-subtitle">
              Updates apply to future purchases only. Existing clinic subscriptions, branch limits, purchased permissions, invoices, and pending payment orders remain unchanged.
            </p>
            <form onSubmit={handleSaveEditedPlan} noValidate>
              <div className="sa-form-grid">
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-name">Plan Name</label>
                  <input
                    id="edit-plan-name"
                    type="text"
                    maxLength={120}
                    required
                    disabled={editSubmitting}
                    value={editForm.name}
                    onChange={(event) => setEditForm({ ...editForm, name: event.target.value })}
                  />
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-type">Plan Type</label>
                  <select
                    id="edit-plan-type"
                    disabled={editSubmitting}
                    value={editForm.planType}
                    onChange={(event) => {
                      const nextType = event.target.value;
                      setEditForm({
                        ...editForm,
                        planType: nextType,
                        price: nextType === "Free" ? "0" : editForm.price,
                      });
                    }}
                  >
                    {SUBSCRIPTION_PLAN_TYPES.map((type) => (
                      <option key={type} value={type}>{type}</option>
                    ))}
                  </select>
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-lab">Lab Access</label>
                  <select
                    id="edit-plan-lab"
                    disabled={editSubmitting}
                    value={editForm.includesLab}
                    onChange={(event) => setEditForm({ ...editForm, includesLab: event.target.value })}
                  >
                    <option value="true">With Lab</option>
                    <option value="false">Without Lab</option>
                  </select>
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-pharmacy">Pharmacy Access</label>
                  <select
                    id="edit-plan-pharmacy"
                    disabled={editSubmitting}
                    value={editForm.includesPharmacy}
                    onChange={(event) => setEditForm({ ...editForm, includesPharmacy: event.target.value })}
                  >
                    <option value="true">With Pharmacy</option>
                    <option value="false">Without Pharmacy</option>
                  </select>
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-cycle">Billing Cycle</label>
                  <select
                    id="edit-plan-cycle"
                    disabled={editSubmitting}
                    value={editForm.months}
                    onChange={(event) => setEditForm({ ...editForm, months: event.target.value })}
                  >
                    {BILLING_CYCLES.map((cycle) => (
                      <option key={cycle.months} value={cycle.months}>{cycle.label}</option>
                    ))}
                  </select>
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-price">Price (INR)</label>
                  <input
                    id="edit-plan-price"
                    type="number"
                    min={editForm.planType === "Free" ? "0" : "0.01"}
                    max={editForm.planType === "Free" ? "0" : "999999999"}
                    step="0.01"
                    required
                    disabled={editSubmitting}
                    value={editForm.price}
                    onChange={(event) => setEditForm({ ...editForm, price: event.target.value })}
                  />
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-branches">Number of Branches</label>
                  <input
                    id="edit-plan-branches"
                    type="number"
                    min="1"
                    max="10000"
                    step="1"
                    required
                    disabled={editSubmitting}
                    value={editForm.maxBranches}
                    onChange={(event) => setEditForm({ ...editForm, maxBranches: event.target.value })}
                  />
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-appointments">Daily Appointment Limit</label>
                  <input
                    id="edit-plan-appointments"
                    type="number"
                    min="1"
                    max="1000000"
                    step="1"
                    required
                    disabled={editSubmitting}
                    value={editForm.dailyAppointmentLimit}
                    onChange={(event) => setEditForm({ ...editForm, dailyAppointmentLimit: event.target.value })}
                  />
                </div>
                <div className="sa-form-field">
                  <label htmlFor="edit-plan-status">Status</label>
                  <select
                    id="edit-plan-status"
                    disabled={editSubmitting}
                    value={editForm.isActive}
                    onChange={(event) => setEditForm({ ...editForm, isActive: event.target.value })}
                  >
                    <option value="true">Active</option>
                    <option value="false">Inactive</option>
                  </select>
                </div>
                <div className="sa-form-field" style={{ gridColumn: "1 / -1" }}>
                  <label htmlFor="edit-plan-benefits">Benefits (one per line)</label>
                  <textarea
                    id="edit-plan-benefits"
                    rows={3}
                    disabled={editSubmitting}
                    value={editForm.benefits}
                    onChange={(event) => setEditForm({ ...editForm, benefits: event.target.value })}
                  />
                </div>
              </div>
              {editError ? (
                <div className="sa-plan-modal-error" role="alert">
                  {editError}
                </div>
              ) : null}
              <div className="sa-subscription-actions" style={{ marginTop: "18px" }}>
                <button
                  type="button"
                  className="sa-btn"
                  onClick={closeEditPlanModal}
                  disabled={editSubmitting}
                >
                  Cancel
                </button>
                <button
                  type="submit"
                  className="sa-btn sa-btn-primary"
                  disabled={editSubmitting}
                >
                  {editSubmitting ? "Saving Changes..." : "Save Changes"}
                </button>
              </div>
            </form>
          </div>
        </div>
      ) : null}

      {deletingPlanTarget ? (
        <div
          className="sa-modal-backdrop"
          role="presentation"
          onClick={(event) => {
            if (event.target === event.currentTarget) closeDeletePlanModal();
          }}
        >
          <div
            className="sa-modal sa-modal--plan-delete"
            role="dialog"
            aria-modal="true"
            aria-labelledby="delete-plan-modal-title"
          >
            <div className="sa-modal-header">
              <h2 id="delete-plan-modal-title">Delete Subscription Plan</h2>
              <button
                type="button"
                className="sa-modal-close"
                aria-label="Close delete confirmation"
                onClick={closeDeletePlanModal}
                disabled={deletingPlan}
              >
                <X size={18} />
              </button>
            </div>
            <p className="sa-plan-modal-subtitle">
              Are you sure you want to delete this subscription plan?
            </p>
            <div className="sa-plan-delete-target">
              <div>{deletingPlanTarget.name}</div>
              <small style={{ color: "#64748b", fontWeight: 400 }}>
                {deletingPlanTarget.planType} · {deletingPlanTarget.billingCycle} · {formatIndianCurrency(deletingPlanTarget.price)}
              </small>
            </div>
            {deleteError ? (
              <div className="sa-plan-modal-error" role="alert">
                {deleteError}
              </div>
            ) : null}
            <div className="sa-subscription-actions" style={{ marginTop: "18px" }}>
              <button
                type="button"
                className="sa-btn"
                onClick={closeDeletePlanModal}
                disabled={deletingPlan}
              >
                Cancel
              </button>
              <button
                type="button"
                className="sa-btn sa-btn-danger"
                onClick={handleConfirmDeletePlan}
                disabled={deletingPlan}
              >
                {deletingPlan ? "Deleting..." : "Delete Plan"}
              </button>
            </div>
          </div>
        </div>
      ) : null}
    </div>
  );
}

export default Subscriptions;
