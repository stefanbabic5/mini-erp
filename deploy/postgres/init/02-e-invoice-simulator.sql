-- Creates the database of the e-invoice simulator and the role that owns it (ADR-0020). The simulator
-- stands in for an external system, so neither side may read the other's data: the simulator's role
-- has no privileges on the tables of mini-erp, and the application role may not connect here.
--
-- The PostgreSQL image runs this file once, when the container starts with an empty data directory. On
-- a volume that already has data, run it once by hand (README, "Quick start").

\getenv simulator_password E_INVOICE_SIMULATOR_PASSWORD

CREATE ROLE e_invoice_simulator WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'simulator_password';
CREATE DATABASE e_invoice_simulator OWNER e_invoice_simulator;
REVOKE CONNECT ON DATABASE e_invoice_simulator FROM PUBLIC;
