-- Commits the enum value before v1.17 uses it (see v1.19.1/01-commit-enum-values.sql for why).
ALTER TYPE public.orderprocessingstate ADD VALUE IF NOT EXISTS 'RetryExhausted';
