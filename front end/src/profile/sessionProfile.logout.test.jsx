import { apiUrl } from "../config/api";
import { canWriteRemoteAuditLog } from "../pages/SUPERADMIN/superAdminApi";
import { logoutAndClearSessions } from "./sessionProfile";

const toBase64Url = (obj) =>
  Buffer.from(JSON.stringify(obj)).toString("base64url");

const makeJwt = (claims) =>
  `${toBase64Url({ alg: "HS256", typ: "JWT" })}.${toBase64Url({
    exp: Math.floor(Date.now() / 1000) + 3600,
    ...claims,
  })}.sig`;

const jsonResponse = (body, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  json: async () => body,
  text: async () => JSON.stringify(body),
});

describe("logoutAndClearSessions", () => {
  const originalFetch = global.fetch;

  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    window.history.pushState({}, "", "/");
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  test("pre-subscription Admin without clinic skips AuditLogs and calls Auth/logout", async () => {
    const token = makeJwt({ userId: "11", role: "Admin" });
    sessionStorage.setItem("adminToken", token);
    sessionStorage.setItem("token", token);
    sessionStorage.setItem("adminRole", "Admin");
    sessionStorage.setItem("adminName", "Pre Clinic Admin");
    sessionStorage.setItem("cmsSubscriptionReturnPath", "/subscribe/10");
    window.history.pushState({}, "", "/clinic/setup");

    global.fetch = jest.fn().mockResolvedValue(jsonResponse({ message: "Logout successful" }));

    await logoutAndClearSessions("admin");

    const calledUrls = global.fetch.mock.calls.map(([url]) => String(url));
    expect(calledUrls).toEqual([apiUrl("Auth/logout")]);
    expect(global.fetch).toHaveBeenCalledWith(
      apiUrl("Auth/logout"),
      expect.objectContaining({
        method: "POST",
        headers: expect.objectContaining({ Authorization: `Bearer ${token}` }),
      })
    );
    expect(sessionStorage.getItem("adminToken")).toBeNull();
    expect(localStorage.getItem("token")).toBeNull();
    expect(sessionStorage.getItem("cmsSubscriptionReturnPath")).toBeNull();
    expect(localStorage.getItem("superadmin_audit_logs")).toBeNull();
  });

  test("pre-subscription Admin with clinic checks subscriptions/my, skips AuditLogs, and clears session", async () => {
    const token = makeJwt({ userId: "12", role: "Admin", HospitalId: "4" });
    sessionStorage.setItem("adminToken", token);
    sessionStorage.setItem("token", token);
    sessionStorage.setItem("adminRole", "Admin");
    sessionStorage.setItem("adminName", "Unsubscribed Admin");
    sessionStorage.setItem("hospitalId", "4");
    window.history.pushState({}, "", "/subscription");

    global.fetch = jest.fn(async (url) => {
      if (String(url).endsWith("/api/subscriptions/my")) {
        return jsonResponse({
          active: false,
          subscriptionStatus: "NeverSubscribed",
          includesCms: false,
        });
      }
      return jsonResponse({ message: "Logout successful" });
    });

    await logoutAndClearSessions("admin");

    const calledUrls = global.fetch.mock.calls.map(([url]) => String(url));
    expect(calledUrls).toContain(apiUrl("subscriptions/my"));
    expect(calledUrls).toContain(apiUrl("Auth/logout"));
    expect(calledUrls.some((url) => url.includes("/api/AuditLogs"))).toBe(false);
    expect(sessionStorage.getItem("adminToken")).toBeNull();
    expect(sessionStorage.getItem("hospitalId")).toBeNull();
    expect(localStorage.getItem("superadmin_audit_logs")).toBeNull();
  });

  test("Admin with expired or non-CMS subscription does not call AuditLogs", async () => {
    const token = makeJwt({ userId: "13", role: "Admin", HospitalId: "5" });
    sessionStorage.setItem("adminToken", token);
    sessionStorage.setItem("adminRole", "Admin");
    window.history.pushState({}, "", "/subscription");

    global.fetch = jest.fn(async () =>
      jsonResponse({
        active: true,
        status: "Active",
        includesCms: false,
      })
    );

    expect(await canWriteRemoteAuditLog(token)).toBe(false);

    await logoutAndClearSessions("admin");
    const calledUrls = global.fetch.mock.calls.map(([url]) => String(url));
    expect(calledUrls.some((url) => url.includes("/api/AuditLogs"))).toBe(false);
    expect(calledUrls).toContain(apiUrl("Auth/logout"));
  });

  test("Admin with active CMS subscription preserves AuditLogs and Auth/logout", async () => {
    const token = makeJwt({ userId: "14", role: "Admin", HospitalId: "6" });
    sessionStorage.setItem("adminToken", token);
    sessionStorage.setItem("token", token);
    sessionStorage.setItem("adminRole", "Admin");
    sessionStorage.setItem("adminName", "Subscribed Admin");
    sessionStorage.setItem("loginIpAddress", "127.0.0.1");
    window.history.pushState({}, "", "/dashboard");

    global.fetch = jest.fn(async (url) => {
      if (String(url).endsWith("/api/subscriptions/my")) {
        return jsonResponse({
          active: true,
          status: "Active",
          subscriptionStatus: "Active",
          includesCms: true,
        });
      }
      if (String(url).endsWith("/api/AuditLogs")) {
        return jsonResponse({ id: 99 });
      }
      return jsonResponse({ message: "Logout successful" });
    });

    await logoutAndClearSessions("admin");

    const calledUrls = global.fetch.mock.calls.map(([url]) => String(url));
    expect(calledUrls).toContain(apiUrl("subscriptions/my"));
    expect(calledUrls).toContain(apiUrl("AuditLogs"));
    expect(calledUrls).toContain(apiUrl("Auth/logout"));
    expect(sessionStorage.getItem("adminToken")).toBeNull();
  });

  test("Super Admin preserves AuditLogs and Auth/logout without calling subscriptions/my", async () => {
    const token = makeJwt({ userId: "1", role: "SuperAdmin" });
    sessionStorage.setItem("superAdminToken", token);
    sessionStorage.setItem("adminToken", token);
    sessionStorage.setItem("token", token);
    sessionStorage.setItem("superAdminRole", "superadmin");
    sessionStorage.setItem("adminRole", "superadmin");
    sessionStorage.setItem("adminName", "Super Admin");
    sessionStorage.setItem("loginIpAddress", "127.0.0.1");
    window.history.pushState({}, "", "/superadmin/dashboard");

    global.fetch = jest.fn().mockResolvedValue(jsonResponse({ ok: true }));

    await logoutAndClearSessions("admin");

    const calledUrls = global.fetch.mock.calls.map(([url]) => String(url));
    expect(calledUrls).not.toContain(apiUrl("subscriptions/my"));
    expect(calledUrls).toContain(apiUrl("AuditLogs"));
    expect(calledUrls).toContain(apiUrl("Auth/logout"));
    expect(sessionStorage.getItem("superAdminToken")).toBeNull();
    expect(sessionStorage.getItem("adminToken")).toBeNull();
  });

  test("Staff role logout sends only Auth/logout and clears role session", async () => {
    const token = makeJwt({ userId: "21", role: "Doctor", HospitalId: "6", DoctorId: "3" });
    sessionStorage.setItem("doctorToken", token);
    sessionStorage.setItem("token", token);
    sessionStorage.setItem("doctorRole", "Doctor");
    sessionStorage.setItem("doctorName", "Dr. Mehta");
    window.history.pushState({}, "", "/doctor/dashboard");

    global.fetch = jest.fn().mockResolvedValue(jsonResponse({ message: "Logout successful" }));

    await logoutAndClearSessions("doctor");

    const calledUrls = global.fetch.mock.calls.map(([url]) => String(url));
    expect(calledUrls).toEqual([apiUrl("Auth/logout")]);
    expect(sessionStorage.getItem("doctorToken")).toBeNull();
  });

  test("Missing or expired session skips remote calls and clears remaining storage", async () => {
    const expiredJwt = makeJwt({
      userId: "99",
      role: "Admin",
      HospitalId: "6",
      exp: Math.floor(Date.now() / 1000) - 60,
    });
    localStorage.setItem("adminToken", expiredJwt);
    localStorage.setItem("token", expiredJwt);
    window.history.pushState({}, "", "/subscription");

    global.fetch = jest.fn();

    await logoutAndClearSessions("admin");

    expect(global.fetch).not.toHaveBeenCalled();
    expect(localStorage.getItem("adminToken")).toBeNull();
    expect(localStorage.getItem("token")).toBeNull();
  });
});
