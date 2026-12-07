import { Link } from "react-router-dom";
import "../styles/legal.css";

/** The public legal and contact pages, in the order every footer lists them. */
export const legalLinks = [
  { to: "/terms", label: "Terms and Conditions" },
  { to: "/privacy", label: "Privacy Policy" },
  { to: "/refund-policy", label: "Refund and cancellation policy" },
  { to: "/contact", label: "Contact" },
] as const;

/** The legal links as a navigation of their own (the sign-in pages, the dashboard, the billing and checkout pages). Footers that already are a navigation map `legalLinks` themselves. */
export function LegalLinks({ className }: { className?: string }) {
  return (
    <nav aria-label="Legal" className={className ? `legal-links ${className}` : "legal-links"}>
      {legalLinks.map((link) => (
        <Link key={link.to} to={link.to}>{link.label}</Link>
      ))}
    </nav>
  );
}
