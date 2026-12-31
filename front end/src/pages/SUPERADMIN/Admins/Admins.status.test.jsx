import React from "react";
import "@testing-library/jest-dom";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import Admins from "./Admins";
import { ToastProvider } from "../../../components/ToastProvider";

jest.mock("./PendingAdminCreations", () => () => <div data-testid="pending-admin-creations" />);

jest.mock("../../../utils/clinicBranding", () => ({
  getDefaultClinicLogo: () => "data:image/svg+xml;utf8,<svg></svg>",
  loadPublicClinicLogo: () => Promise.resolve(""),
}));

const jsonResponse = (body, status = 200) =>
  Promise.resolve({
    ok: status >= 200 && status < 300,
    status,
    headers: { get: () => "application/json" },
    text: () => Promise.resolve(JSON.stringify(body)),
    clone() {
      return this;
    },
  });

describe("SuperAdmin Admins Deactivate & Activate UI", () => {
  const originalFetch = global.fetch;

  beforeEach(() => {
    jest.restoreAllMocks();
    localStorage.clear();
    localStorage.setItem("superAdminToken", "test-superadmin-jwt");
  });

  afterEach(() => {
    global.fetch = originalFetch;
    localStorage.clear();
  });

  test("clicks Deactivate admin and Activate admin using PATCH /api/admins/:id/status and updates status badge", async () => {
    let adminRecord = {
      id: 1,
      name: "Ajay",
      email: "ajay.corporate09@gmail.com",
      mobileNumber: "8787879970",
      clinicName: "Hospitrix",
      hospitalId: 10,
      role: "Admin",
      isActive: true,
      status: "active",
    };

    const statusRequests = [];
    const putAdminRequests = [];

    global.fetch = jest.fn((rawUrl, init = {}) => {
      const url = new URL(String(rawUrl), "http://localhost");
      const method = String(init.method || "GET").toUpperCase();
      const pathname = url.pathname.toLowerCase();

      if (method === "GET" && pathname.endsWith("/api/admins")) {
        return jsonResponse([adminRecord]);
      }

      if (method === "GET" && pathname.endsWith("/api/clinics")) {
        return jsonResponse([{ id: 10, name: "Hospitrix", status: "Active" }]);
      }

      if ((method === "PATCH" || method === "PUT") && pathname.endsWith("/api/admins/1/status")) {
        const parsedBody = init.body ? JSON.parse(init.body) : {};
        const nextStatus = url.searchParams.get("status") || parsedBody.status;
        const isActive = String(nextStatus).toLowerCase() === "active";
        statusRequests.push({
          method,
          path: pathname,
          queryStatus: url.searchParams.get("status"),
          body: parsedBody,
        });
        adminRecord = {
          ...adminRecord,
          isActive,
          status: isActive ? "active" : "inactive",
        };
        return jsonResponse({
          message: `Admin ${isActive ? "activated" : "deactivated"} successfully`,
          id: 1,
          isActive,
          status: isActive ? "Active" : "Inactive",
        });
      }

      if (method === "PUT" && pathname.endsWith("/api/admins/1")) {
        putAdminRequests.push(init.body ? JSON.parse(init.body) : {});
        return jsonResponse({ message: "Admin updated successfully" });
      }

      return jsonResponse({ message: `Unhandled request: ${method} ${pathname}` }, 404);
    });

    render(
      <ToastProvider>
        <Admins />
      </ToastProvider>
    );

    expect(await screen.findByText("Ajay")).toBeInTheDocument();
    const deactivateBtn = await screen.findByRole("button", { name: /Deactivate admin/i });
    expect(screen.getByRole("button", { name: /Edit Record/i })).toBeInTheDocument();
    expect(screen.getAllByText("Active").length).toBeGreaterThanOrEqual(2);

    fireEvent.click(deactivateBtn);

    await waitFor(() => expect(statusRequests).toHaveLength(1));
    expect(statusRequests[0]).toEqual({
      method: "PATCH",
      path: "/api/admins/1/status",
      queryStatus: "Inactive",
      body: { status: "Inactive", isActive: false },
    });
    expect(putAdminRequests).toHaveLength(0);

    const activateBtn = await screen.findByRole("button", { name: /Activate admin/i });
    expect(screen.queryByRole("button", { name: /Edit Record/i })).not.toBeInTheDocument();
    expect(screen.getAllByText("Inactive").length).toBeGreaterThanOrEqual(2);
    expect(await screen.findByText("Admin deactivated successfully")).toBeInTheDocument();

    fireEvent.click(activateBtn);

    await waitFor(() => expect(statusRequests).toHaveLength(2));
    expect(statusRequests[1]).toEqual({
      method: "PATCH",
      path: "/api/admins/1/status",
      queryStatus: "Active",
      body: { status: "Active", isActive: true },
    });

    expect(await screen.findByRole("button", { name: /Deactivate admin/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Edit Record/i })).toBeInTheDocument();
    expect(await screen.findByText("Admin activated successfully")).toBeInTheDocument();
  });

  test("displays error message and leaves status Active if backend rejects status update", async () => {
    global.fetch = jest.fn((rawUrl, init = {}) => {
      const url = new URL(String(rawUrl), "http://localhost");
      const method = String(init.method || "GET").toUpperCase();
      const pathname = url.pathname.toLowerCase();

      if (method === "GET" && pathname.endsWith("/api/admins")) {
        return jsonResponse([
          {
            id: 2,
            name: "Bhargav",
            email: "bhargav.damarla19@gmail.com",
            mobileNumber: "8106471977",
            clinicName: "Aj",
            hospitalId: 11,
            role: "Admin",
            isActive: true,
            status: "active",
          },
        ]);
      }

      if (method === "GET" && pathname.endsWith("/api/clinics")) {
        return jsonResponse([]);
      }

      if (method === "PATCH" && pathname.endsWith("/api/admins/2/status")) {
        return jsonResponse({ message: "Admin status update failed." }, 500);
      }

      return jsonResponse({}, 404);
    });

    render(
      <ToastProvider>
        <Admins />
      </ToastProvider>
    );

    const deactivateBtn = await screen.findByRole("button", { name: /Deactivate admin/i });
    fireEvent.click(deactivateBtn);

    expect((await screen.findAllByText("Admin status update failed.")).length).toBeGreaterThanOrEqual(1);
    expect(screen.getByRole("button", { name: /Deactivate admin/i })).toBeInTheDocument();
  });
});
