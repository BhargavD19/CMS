import React, { useEffect, useRef, useState } from 'react';
import { Eye, EyeOff } from 'lucide-react';
import { Link } from 'react-router-dom';
import {
  registerAdmin,
  verifyAdminRegistrationOtp,
  resendAdminRegistrationOtp,
  unwrapPaymentData,
} from '../../utils/paymentApi';
import {
  getSubscriptionReturnPath,
  sanitizeSubscriptionReturnPath,
  SUBSCRIPTION_RETURN_PATH_KEY,
} from '../../utils/subscriptionFlow';
import './PaymentAdministration.css';

const INDIAN_MOBILE_REGEX = /^[6-9][0-9]{9}$/;

export default function AdminRegistration({ standalone = false, returnTo, onDirtyChange }) {
  const safeReturnTo = sanitizeSubscriptionReturnPath(returnTo);
  const destination = getSubscriptionReturnPath(safeReturnTo) || '/plans';
  const [stage, setStage] = useState('register');
  const [form, setForm] = useState({
    name: '',
    email: '',
    mobileNumber: '',
    password: '',
    otp: '',
  });
  const [acceptedTerms, setAcceptedTerms] = useState(false);
  const [resendCooldown, setResendCooldown] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [showPassword, setShowPassword] = useState(false);
  const lock = useRef(false);

  const hasUnsavedInput =
    stage === 'register' &&
    Boolean(
      form.name.trim() ||
        form.email.trim() ||
        form.mobileNumber.trim() ||
        form.password
    );
  const isDuplicateError = /already|exist|registered|duplicate/i.test(error);

  useEffect(() => {
    if (safeReturnTo && /^\/subscribe\/[1-9]\d*$/.test(safeReturnTo)) {
      sessionStorage.setItem(SUBSCRIPTION_RETURN_PATH_KEY, safeReturnTo);
    }
  }, [safeReturnTo]);

  useEffect(() => {
    onDirtyChange?.(hasUnsavedInput);
  }, [hasUnsavedInput, onDirtyChange]);

  useEffect(() => {
    if (!hasUnsavedInput || busy) return undefined;
    const handleBeforeUnload = (event) => {
      event.preventDefault();
      event.returnValue = '';
    };
    window.addEventListener('beforeunload', handleBeforeUnload);
    return () => window.removeEventListener('beforeunload', handleBeforeUnload);
  }, [busy, hasUnsavedInput]);

  useEffect(() => {
    if (resendCooldown <= 0) return undefined;
    const timer = window.setInterval(() => {
      setResendCooldown((prev) => (prev > 1 ? prev - 1 : 0));
    }, 1000);
    return () => window.clearInterval(timer);
  }, [resendCooldown]);

  const change = (event) => {
    const { name, value } = event.target;
    if (error) setError('');
    setForm((current) => ({ ...current, [name]: value }));
  };

  const perform = async (action) => {
    if (lock.current) return;
    lock.current = true;
    setBusy(true);
    setError('');
    setMessage('');
    try {
      await action();
    } catch (failure) {
      const retrySeconds = Number(failure?.payload?.retryAfterSeconds);
      if (failure?.status === 429 && Number.isFinite(retrySeconds) && retrySeconds > 0) {
        setResendCooldown(Math.ceil(retrySeconds));
      }
      setError(failure.message || 'Unable to complete the request.');
    } finally {
      lock.current = false;
      setBusy(false);
    }
  };

  const checked = (response) => {
    const data = unwrapPaymentData(response);
    if (data?.success === false || data?.isSuccess === false) {
      throw new Error(data.message || 'The request was not accepted.');
    }
    return data;
  };

  const confirmLeaveIfDirty = (event) => {
    if (
      hasUnsavedInput &&
      typeof window !== 'undefined' &&
      typeof window.confirm === 'function' &&
      !window.confirm('You have unsaved registration details. Leaving this screen will clear your entered form data.')
    ) {
      event.preventDefault();
    }
  };

  const submit = (event) => {
    event.preventDefault();
    if (stage === 'register') {
      const trimmedName = form.name.trim();
      const trimmedEmail = form.email.trim();
      const trimmedMobile = form.mobileNumber.trim();

      if (trimmedName.length < 2 || trimmedName.length > 150) {
        setError('Admin name must be between 2 and 150 characters.');
        return;
      }
      if (!trimmedEmail || trimmedEmail.length > 200 || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(trimmedEmail)) {
        setError('Enter a valid email address (up to 200 characters).');
        return;
      }
      if (!INDIAN_MOBILE_REGEX.test(trimmedMobile)) {
        setError('Enter a valid 10-digit Indian mobile number starting with 6–9.');
        return;
      }
      if (!form.password || form.password.length < 8 || form.password.length > 100) {
        setError('Password must be between 8 and 100 characters.');
        return;
      }
      if (!acceptedTerms) {
        setError('Please accept the Terms & Conditions and Privacy Policy before registering.');
        return;
      }
    }

    perform(async () => {
      const email = form.email.trim();
      if (stage === 'register') {
        const result = checked(
          await registerAdmin({
            name: form.name.trim(),
            email,
            mobileNumber: form.mobileNumber.trim(),
            password: form.password,
            acceptTerms: acceptedTerms,
          })
        );
        sessionStorage.setItem(
          'cmsAdminRegistration',
          JSON.stringify({
            name: form.name.trim(),
            email,
            mobileNumber: form.mobileNumber.trim(),
          })
        );
        const cooldown = Number(result?.resendCooldownSeconds);
        setForm((current) => ({ ...current, password: '', otp: '' }));
        setStage('otp');
        setResendCooldown(Number.isFinite(cooldown) && cooldown > 0 ? Math.ceil(cooldown) : 30);
        setMessage('Enter the 6-digit verification OTP sent to your email.');
      } else {
        checked(await verifyAdminRegistrationOtp({ email, otp: form.otp.trim() }));
        setForm((current) => ({ ...current, otp: '' }));
        setStage('verified');
        setMessage('Email verified. Sign in with your Admin account before purchasing a subscription.');
      }
    });
  };

  const switchToOtpStage = () => {
    setStage('otp');
    setForm((current) => ({ ...current, password: '' }));
    setError('');
    setMessage(
      'Enter your registered email and 6-digit OTP below, or request a fresh OTP if your previous code expired.'
    );
  };

  const registrationForm = (
    <>
      {!standalone && stage === 'register' ? (
        <p>Create and verify an Admin account before purchasing a subscription.</p>
      ) : null}
      {stage === 'otp' ? (
        <p className="payment-stage-lead">
          Verify your Admin email address with the 6-digit OTP sent to your inbox.
        </p>
      ) : null}
      {error && (
        <div role="alert">
          <p style={{ margin: 0 }}>{error}</p>
          {isDuplicateError && stage === 'register' ? (
            <p className="payment-alert-hint">
              If this account is not yet OTP-verified, use{' '}
              <button type="button" className="payment-inline-link" onClick={switchToOtpStage}>
                Already registered? Verify email
              </button>{' '}
              or{' '}
              <Link to="/login" state={{ email: form.email, from: destination }}>
                Sign in
              </Link>{' '}
              to continue.
            </p>
          ) : null}
        </div>
      )}
      {message && <p role="status">{message}</p>}

      {stage === 'verified' ? (
        <Link className="payment-primary-link" to="/login" state={{ email: form.email, from: destination }}>
          Sign in and choose your plan
        </Link>
      ) : (
        <form onSubmit={submit} noValidate>
          <fieldset disabled={busy}>
            <div className="payment-api-grid">
              {stage === 'register' && (
                <label>
                  <span>
                    Admin name <span className="payment-required-mark" aria-hidden="true">*</span>
                  </span>
                  <input
                    name="name"
                    value={form.name}
                    onChange={change}
                    placeholder="e.g., Dr. Priya Sharma"
                    minLength={2}
                    maxLength={150}
                    autoComplete="name"
                    required
                  />
                  <small className="payment-field-hint">Full name (2–150 characters).</small>
                </label>
              )}

              <label>
                <span>
                  Registration email <span className="payment-required-mark" aria-hidden="true">*</span>
                </span>
                <input
                  name="email"
                  type="email"
                  value={form.email}
                  onChange={change}
                  placeholder="admin@clinicname.com"
                  maxLength={200}
                  autoComplete="email"
                  required
                />
                <small className="payment-field-hint">
                  Used for OTP verification and Admin portal login.
                </small>
              </label>

              {stage === 'register' ? (
                <>
                  <label>
                    <span>
                      Mobile number <span className="payment-required-mark" aria-hidden="true">*</span>
                    </span>
                    <div className="payment-phone-wrap">
                      <span className="payment-phone-code" aria-hidden="true">+91</span>
                      <input
                        name="mobileNumber"
                        type="tel"
                        value={form.mobileNumber}
                        onChange={change}
                        placeholder="9876543210"
                        inputMode="numeric"
                        pattern="[6-9][0-9]{9}"
                        maxLength={10}
                        autoComplete="tel-national"
                        required
                      />
                    </div>
                    <small className="payment-field-hint">
                      10-digit Indian mobile number starting with 6–9 (country code +91).
                    </small>
                  </label>

                  <label>
                    <span>
                      Registration password <span className="payment-required-mark" aria-hidden="true">*</span>
                    </span>
                    <span className="payment-password-field">
                      <input
                        name="password"
                        type={showPassword ? 'text' : 'password'}
                        value={form.password}
                        onChange={change}
                        placeholder="8 to 100 characters"
                        minLength={8}
                        maxLength={100}
                        autoComplete="new-password"
                        required
                      />
                      <button
                        className="payment-password-toggle"
                        type="button"
                        aria-label={showPassword ? 'Hide registration password' : 'Show registration password'}
                        aria-pressed={showPassword}
                        title={showPassword ? 'Hide password' : 'Show password'}
                        onMouseDown={(event) => event.preventDefault()}
                        onClick={() => setShowPassword((current) => !current)}
                      >
                        {showPassword ? <Eye size={18} /> : <EyeOff size={18} />}
                      </button>
                    </span>
                    <small className="payment-field-hint">
                      8 to 100 characters required (mixing letters, numbers, and symbols recommended).
                    </small>
                  </label>
                </>
              ) : (
                <label>
                  <span>
                    Registration OTP <span className="payment-required-mark" aria-hidden="true">*</span>
                  </span>
                  <input
                    name="otp"
                    value={form.otp}
                    onChange={change}
                    placeholder="Enter 6-digit OTP"
                    inputMode="numeric"
                    pattern="[0-9]{6}"
                    maxLength={6}
                    autoComplete="one-time-code"
                    required
                  />
                  <small className="payment-field-hint">
                    Check your inbox or spam folder for the 6-digit verification code.
                  </small>
                </label>
              )}
            </div>

            {stage === 'register' ? (
              <label className="payment-api-check payment-consent-check">
                <input
                  type="checkbox"
                  name="acceptedTerms"
                  checked={acceptedTerms}
                  onChange={(event) => {
                    setAcceptedTerms(event.target.checked);
                    if (error) setError('');
                  }}
                />
                <span>
                  I agree to the{' '}
                  <Link to="/terms-and-conditions" target="_blank" rel="noopener noreferrer">
                    Terms &amp; Conditions
                  </Link>{' '}
                  and{' '}
                  <Link to="/privacy-policy" target="_blank" rel="noopener noreferrer">
                    Privacy Policy
                  </Link>{' '}
                  and consent to processing my account registration details.
                </span>
              </label>
            ) : null}

            <div className="payment-api-actions payment-api-actions--primary">
              <button type="submit" className="payment-primary-action">
                {busy
                  ? 'Submitting...'
                  : stage === 'register'
                    ? 'Register Admin'
                    : 'Verify registration OTP'}
              </button>

              {stage === 'register' && (
                <button
                  type="button"
                  className="payment-inline-link"
                  onClick={switchToOtpStage}
                >
                  Already registered? Verify email
                </button>
              )}

              {stage === 'otp' && (
                <>
                  <button
                    type="button"
                    disabled={!form.email.trim() || resendCooldown > 0}
                    onClick={() =>
                      perform(async () => {
                        const res = checked(
                          await resendAdminRegistrationOtp({ email: form.email.trim() })
                        );
                        const cooldown = Number(res?.resendCooldownSeconds);
                        setResendCooldown(
                          Number.isFinite(cooldown) && cooldown > 0 ? Math.ceil(cooldown) : 30
                        );
                        setMessage('A new registration OTP has been sent. Please check your email.');
                      })
                    }
                  >
                    {resendCooldown > 0
                      ? `Resend registration OTP (${resendCooldown}s)`
                      : 'Resend registration OTP'}
                  </button>
                  <button
                    type="button"
                    className="payment-inline-link"
                    onClick={() => {
                      setStage('register');
                      setError('');
                      setMessage('');
                    }}
                  >
                    Back to registration
                  </button>
                </>
              )}
            </div>
          </fieldset>
        </form>
      )}

      {stage !== 'verified' && (
        <div className="payment-registration-meta">
          <p>
            Already verified?{' '}
            <Link
              to="/login"
              state={{ email: form.email, from: destination }}
              onClick={confirmLeaveIfDirty}
            >
              Sign in to choose your plan
            </Link>
            .
          </p>
          {hasUnsavedInput || returnTo ? (
            <small className="payment-field-hint">
              {hasUnsavedInput
                ? 'Form inputs are kept in memory only (nothing is stored in browser storage while drafting).'
                : ''}
              {hasUnsavedInput && returnTo ? ' ' : ''}
              {returnTo
                ? 'Your selected subscription plan context will stay intact during verification and sign-in.'
                : ''}
            </small>
          ) : null}
        </div>
      )}
    </>
  );

  return (
    <section className="payment-api-panel" aria-label="Admin registration">
      {standalone ? (
        registrationForm
      ) : (
        <details>
          <summary>Clinic owner registration</summary>
          {registrationForm}
        </details>
      )}
    </section>
  );
}
