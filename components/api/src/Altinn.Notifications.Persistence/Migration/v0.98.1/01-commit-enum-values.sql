-- Commits the enum value before v0.99 uses it (see v1.19.1/01-commit-enum-values.sql for why).
ALTER TYPE public.orderprocessingstate ADD VALUE IF NOT EXISTS 'Retrying';
