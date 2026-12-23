-- Creates the role the API connects as (ADR-0012). The PostgreSQL image runs this file once,
-- when the container starts with an empty data directory, as the owner (POSTGRES_USER).
-- The role gets no table privileges here: each migration grants exactly what the code needs
-- on the tables it creates, so a new table is closed until its migration opens it.

\getenv app_password MINI_ERP_APP_PASSWORD
\getenv database POSTGRES_DB

CREATE ROLE mini_erp_app WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'app_password';
GRANT CONNECT ON DATABASE :"database" TO mini_erp_app;
