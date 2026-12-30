import React, { useEffect, useMemo, useState } from "react";
import { RotateCcw, Save, Upload, X, Eye } from "lucide-react";
import {
  DEFAULT_APP_NAME,
  DEFAULT_BRANDING_TEMPLATES,
  normalizeAppBrandingName,
  resolveBrandingPlaceholders,
} from "../../../config/appBranding";
import { assetUrl } from "../../../config/api";
import BrandLogo from "../../../components/BrandLogo";
import {
  resetBrandingSettings,
  updateBrandingSettings,
  uploadBrandingAsset,
} from "../superAdminApi";

function buildInitialFormState(source) {
  const incoming = source && typeof source === "object" ? source : {};
  const next = { ...DEFAULT_BRANDING_TEMPLATES };
  for (const key of Object.keys(DEFAULT_BRANDING_TEMPLATES)) {
    if (typeof incoming[key] === "string") {
      next[key] = incoming[key];
    }
  }
  next.appName = normalizeAppBrandingName(next.appName || DEFAULT_APP_NAME);
  return next;
}

export default function BrandingSettingsTab({
  initialBranding,
  onSaved,
  onToast,
}) {
  const [form, setForm] = useState(() => buildInitialFormState(initialBranding));
  const [saving, setSaving] = useState(false);
  const [resetting, setResetting] = useState(false);
  const [uploadingAsset, setUploadingAsset] = useState("");
  const [confirmResetOpen, setConfirmResetOpen] = useState(false);
  const [statusMsg, setStatusMsg] = useState("");
  const [errorMsg, setErrorMsg] = useState("");

  useEffect(() => {
    setForm(buildInitialFormState(initialBranding));
  }, [initialBranding]);

  const resolvedPreview = useMemo(() => {
    const appName = normalizeAppBrandingName(form.appName);
    const out = { appName };
    for (const key of Object.keys(DEFAULT_BRANDING_TEMPLATES)) {
      if (key === "appName") continue;
      out[key] = resolveBrandingPlaceholders(form[key], appName);
    }
    out.resolvedLogoUrl = out.logoUrl ? assetUrl(out.logoUrl) : "";
    out.resolvedFaviconUrl = out.faviconUrl ? assetUrl(out.faviconUrl) : "";
    return out;
  }, [form]);

  const handleFieldChange = (field) => (event) => {
    const value = event.target.value;
    setErrorMsg("");
    setStatusMsg("");
    setForm((prev) => ({ ...prev, [field]: value }));
  };

  const handleAssetUpload = async (assetType, event) => {
    const file = event.target.files?.[0];
    event.target.value = "";
    if (!file) return;

    setUploadingAsset(assetType);
    setErrorMsg("");
    setStatusMsg("");
    try {
      const uploaded = await uploadBrandingAsset(file, assetType);
      const urlField = assetType === "favicon" ? "faviconUrl" : "logoUrl";
      setForm((prev) => ({ ...prev, [urlField]: uploaded.url || "" }));
      setStatusMsg(
        `${assetType === "favicon" ? "Favicon" : "Application logo"} uploaded. Click Save Changes to publish.`
      );
    } catch (err) {
      const msg = err?.message || "Failed to upload branding asset.";
      setErrorMsg(msg);
      onToast?.(msg, "error");
    } finally {
      setUploadingAsset("");
    }
  };

  const handleClearAsset = (assetType) => {
    const urlField = assetType === "favicon" ? "faviconUrl" : "logoUrl";
    setForm((prev) => ({ ...prev, [urlField]: "" }));
    setStatusMsg("");
  };

  const handleSave = async (event) => {
    event.preventDefault();
    setSaving(true);
    setErrorMsg("");
    setStatusMsg("");
    try {
      const result = await updateBrandingSettings(form);
      const savedBranding = result?.branding || form;
      setForm(buildInitialFormState(savedBranding));
      setStatusMsg(result?.message || "Branding settings saved successfully.");
      onToast?.(result?.message || "Branding settings saved successfully.", "success");
      onSaved?.(savedBranding);
    } catch (err) {
      const msg = err?.message || "Failed to save branding settings.";
      setErrorMsg(msg);
      onToast?.(msg, "error");
    } finally {
      setSaving(false);
    }
  };

  const handleConfirmReset = async () => {
    setResetting(true);
    setErrorMsg("");
    setStatusMsg("");
    try {
      const result = await resetBrandingSettings();
      const restored = result?.branding || DEFAULT_BRANDING_TEMPLATES;
      setForm(buildInitialFormState(restored));
      setConfirmResetOpen(false);
      setStatusMsg(result?.message || "Branding settings reset to default values.");
      onToast?.(result?.message || "Branding settings reset to default values.", "success");
      onSaved?.(restored);
    } catch (err) {
      const msg = err?.message || "Failed to reset branding settings.";
      setErrorMsg(msg);
      onToast?.(msg, "error");
    } finally {
      setResetting(false);
    }
  };

  const renderPlaceholderHint = (field) => {
    const raw = form[field] || "";
    if (!/\{\{\s*(appName|year)\s*\}\}/i.test(raw)) return null;
    return (
      <span className="sa-branding-resolved-hint">
        Resolved: <strong>{resolvedPreview[field]}</strong>
      </span>
    );
  };

  return (
    <div className="sa-branding-shell">
      <form className="sa-branding-editor" onSubmit={handleSave}>
        <div className="sa-branding-banner">
          <span>
            Supports dynamic tokens <code>{"{{appName}}"}</code> and <code>{"{{year}}"}</code>. Changing{" "}
            <strong>Application Name</strong> automatically updates all templated fields without overwriting custom copy.
          </span>
        </div>

        {errorMsg ? (
          <div className="sa-state sa-state--error" role="alert">
            {errorMsg}
          </div>
        ) : null}
        {statusMsg ? (
          <div className="sa-state" role="status">
            {statusMsg}
          </div>
        ) : null}

        {/* 1. General Branding */}
        <section className="sa-branding-section" aria-label="General Branding">
          <div className="sa-branding-section-head">
            <h3>General Branding</h3>
            <span>Core identity, browser metadata &amp; uploaded assets</span>
          </div>

          <div className="sa-branding-grid">
            <label className="sa-form-field">
              <span>Application Name</span>
              <input
                name="appName"
                value={form.appName}
                onChange={handleFieldChange("appName")}
                placeholder={DEFAULT_APP_NAME}
                required
              />
            </label>

            <label className="sa-form-field">
              <span>Application Full Name</span>
              <input
                name="appFullName"
                value={form.appFullName}
                onChange={handleFieldChange("appFullName")}
                placeholder="{{appName}} Care Management System"
                required
              />
              {renderPlaceholderHint("appFullName")}
            </label>

            <label className="sa-form-field">
              <span>Application Tagline</span>
              <input
                name="appTagline"
                value={form.appTagline}
                onChange={handleFieldChange("appTagline")}
                placeholder="Care Management System"
              />
            </label>

            <label className="sa-form-field">
              <span>Browser Tab Title</span>
              <input
                name="browserTitle"
                value={form.browserTitle}
                onChange={handleFieldChange("browserTitle")}
                placeholder="{{appName}}"
                required
              />
              {renderPlaceholderHint("browserTitle")}
            </label>

            <div className="sa-form-field">
              <span>Application Logo</span>
              <div className="sa-branding-asset-box">
                <div className="sa-branding-asset-thumb">
                  <BrandLogo size={30} logoUrlOverride={resolvedPreview.resolvedLogoUrl} />
                </div>
                <div className="sa-branding-asset-controls">
                  <label className="sa-branding-upload-label">
                    <Upload size={14} />
                    <span>{uploadingAsset === "logo" ? "Uploading..." : "Upload Logo"}</span>
                    <input
                      type="file"
                      accept=".png,.jpg,.jpeg,.webp,image/png,image/jpeg,image/webp"
                      disabled={uploadingAsset !== ""}
                      onChange={(e) => handleAssetUpload("logo", e)}
                    />
                  </label>
                  {form.logoUrl ? (
                    <button
                      type="button"
                      className="sa-branding-clear-btn"
                      onClick={() => handleClearAsset("logo")}
                    >
                      <X size={13} /> Clear
                    </button>
                  ) : null}
                </div>
              </div>
              <input
                aria-label="Application Logo URL"
                value={form.logoUrl}
                onChange={handleFieldChange("logoUrl")}
                placeholder="Optional relative path or HTTPS URL"
                style={{ marginTop: 6 }}
              />
            </div>

            <div className="sa-form-field">
              <span>Favicon</span>
              <div className="sa-branding-asset-box">
                <div className="sa-branding-asset-thumb">
                  {resolvedPreview.resolvedFaviconUrl ? (
                    <img src={resolvedPreview.resolvedFaviconUrl} alt="Favicon preview" />
                  ) : (
                    <BrandLogo size={24} logoUrlOverride="" />
                  )}
                </div>
                <div className="sa-branding-asset-controls">
                  <label className="sa-branding-upload-label">
                    <Upload size={14} />
                    <span>{uploadingAsset === "favicon" ? "Uploading..." : "Upload Favicon"}</span>
                    <input
                      type="file"
                      accept=".png,.jpg,.jpeg,.webp,.ico,image/png,image/jpeg,image/webp,image/x-icon"
                      disabled={uploadingAsset !== ""}
                      onChange={(e) => handleAssetUpload("favicon", e)}
                    />
                  </label>
                  {form.faviconUrl ? (
                    <button
                      type="button"
                      className="sa-branding-clear-btn"
                      onClick={() => handleClearAsset("favicon")}
                    >
                      <X size={13} /> Clear
                    </button>
                  ) : null}
                </div>
              </div>
              <input
                aria-label="Favicon URL"
                value={form.faviconUrl}
                onChange={handleFieldChange("faviconUrl")}
                placeholder="Optional relative path or HTTPS URL"
                style={{ marginTop: 6 }}
              />
            </div>

            <label className="sa-form-field">
              <span>Footer Brand Name</span>
              <input
                name="footerBrandName"
                value={form.footerBrandName}
                onChange={handleFieldChange("footerBrandName")}
                placeholder="{{appName}} Care Management System"
                required
              />
              {renderPlaceholderHint("footerBrandName")}
            </label>

            <label className="sa-form-field">
              <span>Copyright Text</span>
              <input
                name="copyrightText"
                value={form.copyrightText}
                onChange={handleFieldChange("copyrightText")}
                placeholder="© {{year}} {{appName}}. All rights reserved."
              />
              {renderPlaceholderHint("copyrightText")}
            </label>
          </div>
        </section>

        {/* 2. Landing Page Settings */}
        <section className="sa-branding-section" aria-label="Landing Page Settings">
          <div className="sa-branding-section-head">
            <h3>Landing Page Settings</h3>
            <span>Public website header, hero, sections &amp; footer content</span>
          </div>

          <div className="sa-branding-grid">
            <label className="sa-form-field">
              <span>Website Header Brand Name</span>
              <input
                name="headerBrandName"
                value={form.headerBrandName}
                onChange={handleFieldChange("headerBrandName")}
                placeholder="{{appName}}"
                required
              />
              {renderPlaceholderHint("headerBrandName")}
            </label>

            <label className="sa-form-field">
              <span>Header Tagline</span>
              <input
                name="headerTagline"
                value={form.headerTagline}
                onChange={handleFieldChange("headerTagline")}
                placeholder="Leave blank for compact navbar brand"
              />
            </label>

            <label className="sa-form-field">
              <span>Hero Badge Text</span>
              <input
                name="heroBadgeText"
                value={form.heroBadgeText}
                onChange={handleFieldChange("heroBadgeText")}
              />
            </label>

            <label className="sa-form-field">
              <span>Dashboard Preview Brand Name</span>
              <input
                name="dashboardPreviewBrandName"
                value={form.dashboardPreviewBrandName}
                onChange={handleFieldChange("dashboardPreviewBrandName")}
                placeholder="{{appName}}"
                required
              />
              {renderPlaceholderHint("dashboardPreviewBrandName")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Hero Main Heading</span>
              <input
                name="heroHeading"
                value={form.heroHeading}
                onChange={handleFieldChange("heroHeading")}
                required
              />
              {renderPlaceholderHint("heroHeading")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Hero Description</span>
              <textarea
                name="heroDescription"
                rows={2}
                value={form.heroDescription}
                onChange={handleFieldChange("heroDescription")}
                required
              />
              {renderPlaceholderHint("heroDescription")}
            </label>

            <label className="sa-form-field">
              <span>Staff Portal Button Text</span>
              <input
                name="staffPortalButtonText"
                value={form.staffPortalButtonText}
                onChange={handleFieldChange("staffPortalButtonText")}
                required
              />
            </label>

            <label className="sa-form-field">
              <span>Patient Registration Button Text</span>
              <input
                name="patientRegisterButtonText"
                value={form.patientRegisterButtonText}
                onChange={handleFieldChange("patientRegisterButtonText")}
                required
              />
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Features Section Heading</span>
              <input
                name="featuresSectionHeading"
                value={form.featuresSectionHeading}
                onChange={handleFieldChange("featuresSectionHeading")}
                required
              />
              {renderPlaceholderHint("featuresSectionHeading")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Features Section Description</span>
              <textarea
                name="featuresSectionDescription"
                rows={2}
                value={form.featuresSectionDescription}
                onChange={handleFieldChange("featuresSectionDescription")}
                required
              />
              {renderPlaceholderHint("featuresSectionDescription")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Modules Section Heading</span>
              <input
                name="modulesSectionHeading"
                value={form.modulesSectionHeading}
                onChange={handleFieldChange("modulesSectionHeading")}
                required
              />
              {renderPlaceholderHint("modulesSectionHeading")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Modules Section Description</span>
              <textarea
                name="modulesSectionDescription"
                rows={2}
                value={form.modulesSectionDescription}
                onChange={handleFieldChange("modulesSectionDescription")}
                required
              />
              {renderPlaceholderHint("modulesSectionDescription")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Roles Section Heading</span>
              <input
                name="rolesSectionHeading"
                value={form.rolesSectionHeading}
                onChange={handleFieldChange("rolesSectionHeading")}
                required
              />
              {renderPlaceholderHint("rolesSectionHeading")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Roles Section Description</span>
              <textarea
                name="rolesSectionDescription"
                rows={2}
                value={form.rolesSectionDescription}
                onChange={handleFieldChange("rolesSectionDescription")}
                required
              />
              {renderPlaceholderHint("rolesSectionDescription")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Footer Heading</span>
              <input
                name="footerHeading"
                value={form.footerHeading}
                onChange={handleFieldChange("footerHeading")}
                required
              />
              {renderPlaceholderHint("footerHeading")}
            </label>

            <label className="sa-form-field sa-branding-field-full">
              <span>Footer Description</span>
              <textarea
                name="footerDescription"
                rows={2}
                value={form.footerDescription}
                onChange={handleFieldChange("footerDescription")}
                required
              />
              {renderPlaceholderHint("footerDescription")}
            </label>
          </div>
        </section>

        {/* 3. Login Page Settings */}
        <section className="sa-branding-section" aria-label="Login Page Settings">
          <div className="sa-branding-section-head">
            <h3>Login Page Settings</h3>
            <span>Authentication card heading, CTA &amp; security note</span>
          </div>

          <div className="sa-branding-grid">
            <label className="sa-form-field">
              <span>Login Page Heading</span>
              <input
                name="loginHeading"
                value={form.loginHeading}
                onChange={handleFieldChange("loginHeading")}
                placeholder="{{appName}} Login"
                required
              />
              {renderPlaceholderHint("loginHeading")}
            </label>

            <label className="sa-form-field">
              <span>Login Welcome Message</span>
              <input
                name="loginWelcomeMessage"
                value={form.loginWelcomeMessage}
                onChange={handleFieldChange("loginWelcomeMessage")}
                placeholder="Welcome back to {{appName}}"
                required
              />
              {renderPlaceholderHint("loginWelcomeMessage")}
            </label>

            <label className="sa-form-field">
              <span>Login Button Text</span>
              <input
                name="loginButtonText"
                value={form.loginButtonText}
                onChange={handleFieldChange("loginButtonText")}
                required
              />
            </label>

            <label className="sa-form-field">
              <span>Registration Button Text</span>
              <input
                name="loginRegistrationButtonText"
                value={form.loginRegistrationButtonText}
                onChange={handleFieldChange("loginRegistrationButtonText")}
              />
            </label>

            <label className="sa-form-field">
              <span>Security Message</span>
              <input
                name="loginSecurityMessage"
                value={form.loginSecurityMessage}
                onChange={handleFieldChange("loginSecurityMessage")}
              />
            </label>

            <label className="sa-form-field">
              <span>Login Footer Text</span>
              <input
                name="loginFooterText"
                value={form.loginFooterText}
                onChange={handleFieldChange("loginFooterText")}
              />
            </label>
          </div>
        </section>

        {/* 4. Additional Page Settings */}
        <section className="sa-branding-section" aria-label="Additional Page Settings">
          <div className="sa-branding-section-head">
            <h3>Additional Page Settings</h3>
            <span>Registration, password recovery, patient portal &amp; dashboards</span>
          </div>

          <div className="sa-branding-grid">
            <label className="sa-form-field">
              <span>Registration Page Heading</span>
              <input
                name="registerHeading"
                value={form.registerHeading}
                onChange={handleFieldChange("registerHeading")}
                required
              />
              {renderPlaceholderHint("registerHeading")}
            </label>

            <label className="sa-form-field">
              <span>Registration Welcome Message</span>
              <input
                name="registerWelcomeMessage"
                value={form.registerWelcomeMessage}
                onChange={handleFieldChange("registerWelcomeMessage")}
              />
              {renderPlaceholderHint("registerWelcomeMessage")}
            </label>

            <label className="sa-form-field">
              <span>Forgot Password Page Heading</span>
              <input
                name="forgotPasswordHeading"
                value={form.forgotPasswordHeading}
                onChange={handleFieldChange("forgotPasswordHeading")}
                required
              />
            </label>

            <label className="sa-form-field">
              <span>Reset Password Page Heading</span>
              <input
                name="resetPasswordHeading"
                value={form.resetPasswordHeading}
                onChange={handleFieldChange("resetPasswordHeading")}
                required
              />
            </label>

            <label className="sa-form-field">
              <span>Patient Portal Branding</span>
              <input
                name="patientPortalBranding"
                value={form.patientPortalBranding}
                onChange={handleFieldChange("patientPortalBranding")}
                placeholder="{{appName}} Patient Portal"
                required
              />
              {renderPlaceholderHint("patientPortalBranding")}
            </label>

            <label className="sa-form-field">
              <span>Dashboard Branding</span>
              <input
                name="dashboardBranding"
                value={form.dashboardBranding}
                onChange={handleFieldChange("dashboardBranding")}
                placeholder="{{appName}}"
                required
              />
              {renderPlaceholderHint("dashboardBranding")}
            </label>
          </div>
        </section>

        <div className="sa-branding-actions">
          <button
            type="button"
            className="sa-branding-danger-btn"
            disabled={saving || resetting}
            onClick={() => setConfirmResetOpen(true)}
          >
            <RotateCcw size={15} />
            Reset to Default
          </button>

          <div className="sa-branding-actions-group">
            <button
              className="sa-btn sa-btn-primary"
              type="submit"
              disabled={saving || resetting || uploadingAsset !== ""}
            >
              <Save size={15} />
              {saving ? "Saving Branding..." : "Save Changes"}
            </button>
          </div>
        </div>
      </form>

      {/* Live Preview Panel */}
      <aside className="sa-branding-preview-card" aria-label="Live Preview">
        <div className="sa-branding-section-head" style={{ marginBottom: 0 }}>
          <h3>
            <Eye size={15} style={{ verticalAlign: "text-bottom", marginRight: 6 }} />
            Live Preview
          </h3>
          <span>{resolvedPreview.appFullName}</span>
        </div>

        <div className="sa-preview-browser-tab" title="Browser Tab Preview">
          {resolvedPreview.resolvedFaviconUrl ? (
            <img src={resolvedPreview.resolvedFaviconUrl} alt="Tab favicon preview" />
          ) : (
            <BrandLogo size={16} logoUrlOverride={resolvedPreview.resolvedLogoUrl} />
          )}
          <span>{resolvedPreview.browserTitle}</span>
        </div>

        <div className="sa-preview-surface">
          <div className="sa-preview-header-bar">
            <div className="sa-preview-brand">
              <BrandLogo size={24} logoUrlOverride={resolvedPreview.resolvedLogoUrl} />
              <div>
                <strong>{resolvedPreview.headerBrandName}</strong>
                {resolvedPreview.headerTagline ? <small>{resolvedPreview.headerTagline}</small> : null}
              </div>
            </div>
            <span className="sa-preview-badge">{resolvedPreview.dashboardPreviewBrandName}</span>
          </div>

          {resolvedPreview.heroBadgeText ? (
            <span className="sa-preview-badge">{resolvedPreview.heroBadgeText}</span>
          ) : null}
          <h4 className="sa-preview-hero-title">{resolvedPreview.heroHeading}</h4>
          <p className="sa-preview-hero-desc">{resolvedPreview.heroDescription}</p>
          <div className="sa-preview-cta-row">
            <span className="sa-preview-btn-primary">{resolvedPreview.staffPortalButtonText}</span>
            <span className="sa-preview-btn-secondary">{resolvedPreview.patientRegisterButtonText}</span>
          </div>
        </div>

        <div className="sa-preview-login-box">
          <div style={{ display: "inline-flex", justifyContent: "center" }}>
            <BrandLogo size={32} logoUrlOverride={resolvedPreview.resolvedLogoUrl} />
          </div>
          <h4>{resolvedPreview.loginHeading}</h4>
          <p>{resolvedPreview.loginWelcomeMessage}</p>
          <div className="sa-preview-cta-row" style={{ justifyContent: "center", marginBottom: 8 }}>
            <span className="sa-preview-btn-primary">{resolvedPreview.loginButtonText}</span>
            {resolvedPreview.loginRegistrationButtonText ? (
              <span className="sa-preview-btn-secondary">{resolvedPreview.loginRegistrationButtonText}</span>
            ) : null}
          </div>
          {resolvedPreview.loginSecurityMessage ? (
            <p style={{ margin: 0, fontSize: 11 }}>{resolvedPreview.loginSecurityMessage}</p>
          ) : null}
        </div>

        <div className="sa-preview-footer-box">
          <div>
            <strong>{resolvedPreview.footerBrandName}</strong>
          </div>
          <div>{resolvedPreview.footerHeading}</div>
          {resolvedPreview.copyrightText ? (
            <div style={{ marginTop: 4, color: "#64748b" }}>{resolvedPreview.copyrightText}</div>
          ) : null}
        </div>
      </aside>

      {confirmResetOpen ? (
        <div className="sa-branding-modal-backdrop" role="presentation">
          <div
            className="sa-branding-modal"
            role="dialog"
            aria-modal="true"
            aria-labelledby="sa-reset-branding-title"
          >
            <h4 id="sa-reset-branding-title">Reset Branding Settings to Default?</h4>
            <p>
              This will restore <strong>{DEFAULT_APP_NAME}</strong> default names, headings, messages,
              and icons across your landing page, login page, portals, and browser title, and remove
              uploaded custom branding assets. Hospital and clinic names will not be changed.
            </p>
            <div className="sa-branding-modal-actions">
              <button
                type="button"
                className="sa-btn sa-btn-secondary"
                disabled={resetting}
                onClick={() => setConfirmResetOpen(false)}
              >
                Cancel
              </button>
              <button
                type="button"
                className="sa-branding-danger-btn"
                disabled={resetting}
                onClick={handleConfirmReset}
              >
                {resetting ? "Resetting..." : "Confirm Reset"}
              </button>
            </div>
          </div>
        </div>
      ) : null}
    </div>
  );
}
