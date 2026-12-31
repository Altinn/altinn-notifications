-- PostgreSQL does not allow a new enum value to be used in the transaction that added it
-- (error 55P04, "unsafe use of new value"), unless the enum type was created in that same
-- transaction. v1.20 adds 'Retrying' and uses it in partial index predicates right away, so the
-- value is added here, in a version of its own, and committed before v1.20 runs.
-- This relies on Yuniql running each version in its own transaction (TransactionMode = "version").
-- The statements are idempotent: on a database where v1.20 is already applied they do nothing.
ALTER TYPE public.smsnotificationresulttype ADD VALUE IF NOT EXISTS 'Retrying';
ALTER TYPE public.emailnotificationresulttype ADD VALUE IF NOT EXISTS 'Retrying';
