import React, { useCallback, useEffect, useMemo, useState } from "react";
import { ArrowRight, Check, RefreshCw, X } from "lucide-react";
import { useNavigate } from "react-router-dom";
import { formatIndianCurrency } from "../utils/format";
import {
  fetchSubscriptionPlans,
  rememberSubscriptionPlan,
} from "../utils/subscriptionFlow";

const PLAN_TIERS = [
  {
    type: "Basic",
    kicker: "For growing clinics",
    description: "Essential outpatient, appointment, doctor, and OPD billing operations.",
    ctaLabel: "Choose Plan",
    isPopular: false,
  },
  {
    type: "Super",
    kicker: "Complete clinical workflow",
    description: "Expanded multi-branch capacity with flexible diagnostic module options.",
    ctaLabel: "Choose Plan",
    isPopular: true,
  },
  {
    type: "Premium",
    kicker: "High-volume hospital suite",
    description: "Maximum clinic scale, high daily capacity, and full operational controls.",
    ctaLabel: "Choose Plan",
    isPopular: false,
  },
];

const BILLING_CYCLES = [
  { key: "monthly", label: "Monthly", durationMonths: 1 },
  { key: "annual", label: "Annually", durationMonths: 12 },
];

const MODULE_VARIANT_ORDER = [
  { key: "core", lab: false, pharmacy: false, label: "CMS Core" },
  { key: "lab", lab: true, pharmacy: false, label: "CMS + Lab" },
  { key: "pharmacy", lab: false, pharmacy: true, label: "CMS + Pharmacy" },
  { key: "full", lab: true, pharmacy: true, label: "CMS + Lab + Pharmacy" },
];

const formatPriceDisplay = (price) =>
  formatIndianCurrency(price).replace(/\.00$/, "");

const getVariantKey = (plan) => {
  const lab = Boolean(plan?.includesLab);
  const pharmacy = Boolean(plan?.includesPharmacy);
  const match = MODULE_VARIANT_ORDER.find(
    (entry) => entry.lab === lab && entry.pharmacy === pharmacy
  );
  return match?.key || "core";
};

const getVariantLabel = (plan) => {
  const lab = Boolean(plan?.includesLab);
  const pharmacy = Boolean(plan?.includesPharmacy);
  const match = MODULE_VARIANT_ORDER.find(
    (entry) => entry.lab === lab && entry.pharmacy === pharmacy
  );
  return match?.label || "CMS Core";
};

const getVariantRank = (plan) => {
  const lab = Boolean(plan?.includesLab);
  const pharmacy = Boolean(plan?.includesPharmacy);
  const idx = MODULE_VARIANT_ORDER.findIndex(
    (entry) => entry.lab === lab && entry.pharmacy === pharmacy
  );
  return idx >= 0 ? idx : 99;
};

const getDurationSuffix = (durationMonths) => {
  const months = Number(durationMonths);
  if (months === 1) return "/month";
  if (months === 12) return "/year";
  return months > 0 ? `/${months} months` : "";
};

const getPlanFeatureRows = (plan) => {
  if (!plan) return [];

  const maxBranches = Number(plan.maxBranches);
  const dailyLimit = Number(plan.dailyAppointmentLimit);

  const rows = [
    {
      key: "cms",
      text: "Clinic Management System (Patients, Doctors, OPD Billing)",
      included: Boolean(plan.includesCms),
    },
    {
      key: "branches",
      text:
        Number.isFinite(maxBranches) && maxBranches > 0
          ? `${maxBranches} clinic ${maxBranches === 1 ? "branch" : "branches"} included`
          : "Branch capacity per plan settings",
      included: Number.isFinite(maxBranches) && maxBranches > 0,
    },
    {
      key: "appointments",
      text:
        Number.isFinite(dailyLimit) && dailyLimit > 0
          ? `Up to ${dailyLimit.toLocaleString("en-IN")} appointments/day`
          : "Daily appointments per plan settings",
      included: Number.isFinite(dailyLimit) && dailyLimit > 0,
    },
    {
      key: "lab",
      text: plan.includesLab
        ? "Laboratory Management & Diagnostic Reports"
        : "Laboratory Management",
      included: Boolean(plan.includesLab),
    },
    {
      key: "pharmacy",
      text: plan.includesPharmacy
        ? "Pharmacy Inventory & Prescription Billing"
        : "Pharmacy Management",
      included: Boolean(plan.includesPharmacy),
    },
  ];

  const seen = new Set(rows.map((item) => item.text.toLowerCase()));
  const backendBenefits = Array.isArray(plan.benefits) ? plan.benefits : [];
  backendBenefits.forEach((raw, index) => {
    const label = String(raw || "").trim();
    if (!label) return;
    const normalized = label.toLowerCase();
    if (seen.has(normalized)) return;
    seen.add(normalized);
    rows.push({
      key: `benefit-${index}`,
      text: label,
      included: true,
    });
  });

  return rows;
};

const isPublicPricingEligiblePlan = (plan) => {
  if (!plan || !plan.id || !plan.isActive || plan.isDeleted || !plan.includesCms) {
    return false;
  }
  const type = String(plan.planType || "").trim();
  const duration = Number(plan.durationMonths);
  const price = Number(plan.price);

  // Public pricing displays Monthly (1m) and Annual (12m) tiers (Basic, Super, Premium);
  // 3-month and 6-month configurations remain supported in checkout/renewals/SuperAdmin.
  return (
    ["Basic", "Super", "Premium"].includes(type) &&
    (duration === 1 || duration === 12) &&
    Number.isFinite(price) &&
    price >= 0.01
  );
};

export default function SubscriptionPlans() {
  const navigate = useNavigate();
  const [plans, setPlans] = useState([]);
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState("");
  const [billingCycle, setBillingCycle] = useState("monthly");
  const [selectedVariantByTier, setSelectedVariantByTier] = useState({});

  const loadPlans = useCallback(async () => {
    setLoading(true);
    setLoadError("");
    try {
      const items = await fetchSubscriptionPlans();
      setPlans(items.filter(isPublicPricingEligiblePlan));
    } catch (error) {
      setPlans([]);
      setLoadError(
        error?.message || "Unable to load subscription plans right now."
      );
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    loadPlans();
  }, [loadPlans]);

  const targetMonths = billingCycle === "annual" ? 12 : 1;

  // Compute maximum real annual percentage savings strictly from equivalent
  // active Monthly (1m) and Annual (12m) paid configurations in the database.
  const annualSavingsBadge = useMemo(() => {
    const monthlyPaid = plans.filter(
      (p) => Number(p.durationMonths) === 1 && Number(p.price) > 0
    );
    const annualPaid = plans.filter(
      (p) => Number(p.durationMonths) === 12 && Number(p.price) > 0
    );

    let bestPercent = 0;
    annualPaid.forEach((annualPlan) => {
      const monthlyMatch = monthlyPaid.find(
        (m) =>
          m.planType === annualPlan.planType &&
          Boolean(m.includesLab) === Boolean(annualPlan.includesLab) &&
          Boolean(m.includesPharmacy) === Boolean(annualPlan.includesPharmacy)
      );
      if (!monthlyMatch) return;
      const annualizedCost = Number(monthlyMatch.price) * 12;
      const actualAnnualCost = Number(annualPlan.price);
      if (annualizedCost > actualAnnualCost && annualizedCost > 0) {
        const pct = Math.round(((annualizedCost - actualAnnualCost) / annualizedCost) * 100);
        if (pct > bestPercent) bestPercent = pct;
      }
    });

    return bestPercent >= 1 ? `Save ${bestPercent}%` : "";
  }, [plans]);

  const cardModels = useMemo(() => {
    return PLAN_TIERS.map((tier) => {
      const availableVariants = plans
        .filter((p) => p.planType === tier.type && Number(p.durationMonths) === targetMonths)
        .sort((a, b) => {
          const rankDiff = getVariantRank(a) - getVariantRank(b);
          if (rankDiff !== 0) return rankDiff;
          return Number(a.price) - Number(b.price) || Number(a.id) - Number(b.id);
        });

      const chosenKey = selectedVariantByTier[tier.type];
      const activePlan =
        availableVariants.find((p) => getVariantKey(p) === chosenKey) ||
        availableVariants[0] ||
        null;

      // Calculate exact per-tier savings vs equivalent monthly plan when Annually is active.
      let tierSavingsNote = "";
      if (
        billingCycle === "annual" &&
        activePlan &&
        Number(activePlan.durationMonths) === 12
      ) {
        const monthlyEquivalent = plans.find(
          (m) =>
            m.planType === activePlan.planType &&
            Number(m.durationMonths) === 1 &&
            Boolean(m.includesLab) === Boolean(activePlan.includesLab) &&
            Boolean(m.includesPharmacy) === Boolean(activePlan.includesPharmacy)
        );
        if (monthlyEquivalent) {
          const yearlyMonthlyCost = Number(monthlyEquivalent.price) * 12;
          const savingsAmount = yearlyMonthlyCost - Number(activePlan.price);
          if (savingsAmount > 0) {
            const pct = Math.round((savingsAmount / yearlyMonthlyCost) * 100);
            tierSavingsNote = `Save ${formatPriceDisplay(savingsAmount)} (${pct}%) vs monthly`;
          }
        }
      }

      return {
        tier,
        variants: availableVariants,
        activePlan,
        tierSavingsNote,
        isAvailable: Boolean(activePlan),
      };
    });
  }, [plans, targetMonths, billingCycle, selectedVariantByTier]);

  const selectPlan = (plan) => {
    if (!plan?.id) return;
    rememberSubscriptionPlan(plan);
    navigate(`/subscribe/${plan.id}`);
  };

  return (
    <section className="landing-pricing-section" id="subscription-plans">
      <div className="landing-pricing-head">
        <h2>Pulseleef Pricing</h2>

        <div className="pulse-billing-toggle-wrap">
          <div className="pulse-billing-toggle" role="group" aria-label="Billing frequency">
            {BILLING_CYCLES.map((cycle) => {
              const isSelected = billingCycle === cycle.key;
              return (
                <button
                  key={cycle.key}
                  type="button"
                  className={`pulse-billing-btn${isSelected ? " is-active" : ""}`}
                  aria-pressed={isSelected}
                  onClick={() => setBillingCycle(cycle.key)}
                >
                  <span>{cycle.label}</span>
                  {cycle.key === "annual" && annualSavingsBadge ? (
                    <span className="pulse-billing-save">{annualSavingsBadge}</span>
                  ) : null}
                </button>
              );
            })}
          </div>
        </div>
      </div>

      {loading ? (
        <div className="landing-plan-state" role="status" aria-live="polite">
          Loading subscription plans...
        </div>
      ) : loadError ? (
        <div className="landing-plan-state is-error" role="alert">
          <p>{loadError}</p>
          <button
            type="button"
            className="pulse-retry-btn"
            onClick={loadPlans}
          >
            <RefreshCw size={15} aria-hidden="true" />
            <span>Retry</span>
          </button>
        </div>
      ) : plans.length === 0 ? (
        <div className="landing-plan-state" role="status">
          No public subscription plans are currently active. Please check back shortly.
        </div>
      ) : (
        <div className="pulse-pricing-grid">
          {cardModels.map(({ tier, variants, activePlan, tierSavingsNote, isAvailable }) => {
            const features = getPlanFeatureRows(activePlan);

            return (
              <article
                key={tier.type}
                className={`pulse-pricing-card${tier.isPopular ? " is-popular" : ""}${
                  !isAvailable ? " is-unavailable" : ""
                }`}
                aria-label={`${tier.type} plan`}
              >
                {tier.isPopular ? (
                  <span className="pulse-popular-pill">Most Popular</span>
                ) : null}

                <div className="pulse-card-top">
                  <span className="pulse-card-kicker">{tier.kicker}</span>
                  <h3 className="pulse-card-title">{tier.type}</h3>
                  <p className="pulse-card-subtitle">{tier.description}</p>
                </div>

                <div className="pulse-card-price-row">
                  {isAvailable ? (
                    <>
                      <strong className="pulse-card-price">
                        {formatPriceDisplay(activePlan.price)}
                      </strong>
                      <span className="pulse-card-duration">
                        {getDurationSuffix(activePlan.durationMonths)}
                      </span>
                    </>
                  ) : (
                    <>
                      <strong className="pulse-card-price is-muted-price">
                        Unavailable
                      </strong>
                      <span className="pulse-card-duration">
                        {billingCycle === "annual" ? "Not offered annually" : "Not offered monthly"}
                      </span>
                    </>
                  )}
                </div>

                <p className="pulse-card-savings-note">
                  {isAvailable ? tierSavingsNote || "\u00A0" : "Unavailable for this billing period"}
                </p>

                <button
                  type="button"
                  className="pulse-card-cta"
                  disabled={!isAvailable}
                  onClick={() => selectPlan(activePlan)}
                >
                  <span>
                    {isAvailable ? tier.ctaLabel : "Currently Unavailable"}
                  </span>
                  {isAvailable ? <ArrowRight size={16} aria-hidden="true" /> : null}
                </button>

                {isAvailable ? (
                  <div className="pulse-module-selector">
                    <span className="pulse-module-label">
                      {variants.length > 1 ? "Select included modules" : "Included modules"}
                    </span>
                    {variants.length > 1 ? (
                      <div
                        className="pulse-module-pills"
                        role="group"
                        aria-label={`${tier.type} module options`}
                      >
                        {variants.map((variant) => {
                          const key = getVariantKey(variant);
                          const selected = variant.id === activePlan.id;
                          return (
                            <button
                              key={variant.id}
                              type="button"
                              className={`pulse-module-pill${selected ? " is-selected" : ""}`}
                              aria-pressed={selected}
                              onClick={() =>
                                setSelectedVariantByTier((prev) => ({
                                  ...prev,
                                  [tier.type]: key,
                                }))
                              }
                            >
                              {getVariantLabel(variant)}
                            </button>
                          );
                        })}
                      </div>
                    ) : (
                      <span className="pulse-module-static">
                        {getVariantLabel(activePlan)}
                      </span>
                    )}
                  </div>
                ) : null}

                <ul className="pulse-features-list" aria-label={`${tier.type} plan features`}>
                  {isAvailable ? (
                    features.map((item) => (
                      <li
                        key={item.key}
                        className={`pulse-feature-item${item.included ? "" : " is-muted"}`}
                      >
                        {item.included ? (
                          <Check
                            size={16}
                            strokeWidth={2.5}
                            className="pulse-feature-icon is-included"
                            aria-hidden="true"
                          />
                        ) : (
                          <X
                            size={16}
                            strokeWidth={2.2}
                            className="pulse-feature-icon is-excluded"
                            aria-hidden="true"
                          />
                        )}
                        <span>{item.text}</span>
                      </li>
                    ))
                  ) : (
                    <li className="pulse-feature-item is-muted">
                      <X
                        size={16}
                        strokeWidth={2.2}
                        className="pulse-feature-icon is-excluded"
                        aria-hidden="true"
                      />
                      <span>
                        No active {tier.type} configuration is published for{" "}
                        {billingCycle === "annual" ? "annual" : "monthly"} billing.
                      </span>
                    </li>
                  )}
                </ul>
              </article>
            );
          })}
        </div>
      )}
    </section>
  );
}
