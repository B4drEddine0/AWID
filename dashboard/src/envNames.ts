// The name-based rule that decides whether an environment variable is a secret. It is the SAME rule as Awid.Cli.Deploy.Init.SecretNames (the CLI); both are pinned to one table,
// src/secret-names-cases.json, by tests on each side, so the dashboard and `awid deploy env set` never disagree about a name.
//
// The default is SECRET: a name is plain only when it is positively known to hold no credential (a well-known name, a public build-time prefix, a clearly non-sensitive suffix)
// AND contains no credential word. A wrongly masked value costs a click; a wrongly visible one is a leak.

const credentialWords = [
  "SECRET", "PASSWORD", "PASSWD", "PASSPHRASE", "TOKEN", "PRIVATE_KEY", "PRIVATEKEY", "API_KEY", "APIKEY", "ACCESS_KEY", "SIGNING_KEY", "ENCRYPTION_KEY",
  "SECRET_KEY", "CREDENTIAL", "CLIENT_SECRET", "AUTH_KEY", "MASTER_KEY", "JWT", "SALT", "DSN", "CONNECTION_STRING", "CONNECTIONSTRING", "DATABASE_URL", "DB_URL",
  "REDIS_URL", "MONGO", "AMQP", "SMTP_URL", "WEBHOOK_URL", "BEARER", "COOKIE_SECRET", "SESSION_SECRET",
];

const knownPlain = new Set([
  "NODE_ENV", "PORT", "HOST", "HOSTNAME", "LOG_LEVEL", "LOGLEVEL", "TZ", "LANG", "LC_ALL", "DEBUG", "APP_ENV", "APP_NAME", "APP_URL", "APP_DEBUG", "APP_LOCALE",
  "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_URLS", "RAILS_ENV", "RACK_ENV", "FLASK_ENV", "PYTHONUNBUFFERED", "NEXT_TELEMETRY_DISABLED",
  "WEB_CONCURRENCY", "NODE_OPTIONS", "JAVA_OPTS", "JAVA_TOOL_OPTIONS", "SPRING_PROFILES_ACTIVE", "LOG_FORMAT", "TRUST_PROXY", "BASE_URL", "PUBLIC_URL",
]);

/** Prefixes of variables a framework compiles into PUBLIC browser code at BUILD time. */
export const publicBuildPrefixes = ["NEXT_PUBLIC_", "VITE_", "REACT_APP_", "PUBLIC_", "NUXT_PUBLIC_", "VUE_APP_", "EXPO_PUBLIC_", "GATSBY_"];

const plainSuffixes = ["_ENABLED", "_DISABLED", "_ENV", "_MODE", "_LEVEL", "_PORT", "_TIMEOUT", "_LIMIT", "_REGION", "_LOCALE", "_THEME", "_FLAG"];

export interface Classification { secret: boolean; reason: string }

export function isPublicBuildName(name: string): boolean {
  const upper = name.toUpperCase();
  return publicBuildPrefixes.some((p) => upper.startsWith(p));
}

/** The decision and the reason in words, so it is never a mystery why a value is masked. */
export function classifyName(name: string): Classification {
  const upper = (name ?? "").toUpperCase();
  const word = credentialWords.find((w) => upper.includes(w));
  if (word) return { secret: true, reason: `the name contains '${word}'` };
  if (knownPlain.has(upper)) return { secret: false, reason: "a well-known non-sensitive name" };
  if (isPublicBuildName(upper)) return { secret: false, reason: "a public build-time prefix: the value is compiled into browser code and is public by design" };
  if (plainSuffixes.some((s) => upper.endsWith(s))) return { secret: false, reason: "a non-sensitive name pattern" };
  return { secret: true, reason: "not recognised as non-sensitive, so it is treated as a secret" };
}
