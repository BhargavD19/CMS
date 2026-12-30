import React, { useEffect, useState } from "react";
import { HeartPulse } from "lucide-react";
import { useAppBranding } from "../config/appBranding";

/**
 * Renders the dynamically configured platform logo (with safe fallback to HeartPulse icon).
 */
export default function BrandLogo({
  size = 22,
  strokeWidth = 2.4,
  className = "",
  imgClassName = "",
  alt = "",
  logoUrlOverride = null,
}) {
  const { appName, branding } = useAppBranding();
  const src = logoUrlOverride !== null ? logoUrlOverride : branding?.resolvedLogoUrl || "";
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    setFailed(false);
  }, [src]);

  if (src && !failed) {
    return (
      <img
        src={src}
        alt={alt || `${appName} logo`}
        className={`brand-logo-img ${imgClassName} ${className}`.trim()}
        style={{
          width: size,
          height: size,
          objectFit: "contain",
          borderRadius: 6,
          display: "block",
          flexShrink: 0,
        }}
        onError={() => setFailed(true)}
      />
    );
  }

  return <HeartPulse size={size} strokeWidth={strokeWidth} className={className} aria-hidden="true" />;
}
