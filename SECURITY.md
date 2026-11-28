# Security policy

Report vulnerabilities through [private vulnerability reporting](https://github.com/philfanzhou/Exercita/security/advisories/new). Include the affected commit or version, impact, and steps to reproduce with synthetic data.

Exercita trusts the calling portal to authenticate users and authorize student and teacher operations. Restrict HTTP access to trusted callers. Inject database and Consul credentials at deployment time and protect the Consul cache as sensitive runtime data.
