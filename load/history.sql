-- History for the load test: :orders sales orders, half for each tenant, each shipped and invoiced in the last
-- calendar year, with the master data, the stock and the ledger behind them. The rows are the ones the API writes; making them
-- through the API would take many times longer. Only for an empty database that is thrown away afterwards.

\set ON_ERROR_STOP on
SET synchronous_commit = off;

SELECT count(*) > 0 AS used FROM sales.sales_orders \gset
\if :used
  \warn 'This database already has sales orders. The history needs an empty one.'
  SELECT 1 / 0;
\endif

BEGIN;

CREATE TEMP TABLE company AS
SELECT * FROM (VALUES
  ('a1fa0000-0000-0000-0000-000000000001'::uuid, 'Alfa d.o.o.', '101134702', '17162543', uuidv7(), uuidv7()),
  ('b37a0000-0000-0000-0000-000000000002'::uuid, 'Beta d.o.o.', '100002887', '07023014', uuidv7(), uuidv7())
) AS c (tenant, name, tax_id, registration_no, unit_id, warehouse_id);

-- The audit trail (ADR-0030) stays off while the history is written: it would record every row of it.
SET app.origin = 'Background'; -- as the API does, or every posted row would count as one written past it
INSERT INTO platform.audit_settings (tenant_id, is_enabled, keep_months) SELECT tenant, false, 12 FROM company;

INSERT INTO platform.company_information (tenant_id, name, tax_id, registration_no, address, postal_code, city, created_at, updated_at)
SELECT tenant, name, tax_id, registration_no, 'Ulica 1', '11000', 'Beograd', now(), now() FROM company;

INSERT INTO catalog.units_of_measure (id, tenant_id, code, official_code, created_at, updated_at)
SELECT unit_id, tenant, 'PCS', 'H87', now(), now() FROM company;

INSERT INTO inventory.warehouses (id, tenant_id, code, name, created_at, updated_at)
SELECT warehouse_id, tenant, 'MAIN', 'Main warehouse', now(), now() FROM company;

-- 200 items, and one that many orders of the test want at the same time.
CREATE TEMP TABLE item AS
SELECT tenant, k, uuidv7() AS id, CASE k WHEN 200 THEN 'HOT' ELSE 'ITEM-' || lpad(k::text, 3, '0') END AS sku, 'Item ' || k AS name, (10 + k)::numeric AS price
FROM company, generate_series(0, 200) AS k;

INSERT INTO catalog.items (id, tenant_id, sku, name, unit_price, vat_rate, is_blocked, created_at, updated_at, unit_of_measure_id, has_ledger_entries)
SELECT i.id, tenant, sku, i.name, price, 'Standard', false, now(), now(), unit_id, true FROM item i JOIN company USING (tenant);

CREATE TEMP TABLE customer AS
SELECT tenant, k, uuidv7() AS id, 'Customer ' || k AS name, (200000000 + k)::text AS tax_id, (20000000 + k)::text AS registration_no
FROM company, generate_series(0, 999) AS k;

INSERT INTO sales.customers (id, tenant_id, no, name, tax_id, registration_no, address, postal_code, city, is_blocked, created_at, updated_at)
SELECT id, tenant, 'CUST-' || lpad((k + 1)::text, 5, '0'), name, tax_id, registration_no, 'Bulevar 1', '21000', 'Novi Sad', false, now(), now() FROM customer;

-- The stock comes in once, at the start of the year.
CREATE TEMP TABLE receipt AS SELECT tenant, uuidv7() AS id, date_trunc('year', now()) - interval '1 year' AS at FROM company;

INSERT INTO inventory.posted_receipts (id, tenant_id, no, warehouse_id, posted_at, posted_by)
SELECT id, tenant, 'RCPT-00001', warehouse_id, at, 'history' FROM receipt JOIN company USING (tenant);

INSERT INTO inventory.posted_receipt_lines (id, tenant_id, receipt_id, line_no, item_id, sku, item_name, quantity)
SELECT uuidv7(), i.tenant, r.id, k + 1, i.id, sku, name, 10000000 FROM item i JOIN receipt r USING (tenant);

INSERT INTO inventory.inventory_ledger_entries (id, tenant_id, item_id, warehouse_id, entry_type, quantity, document_type, document_no, posted_at, posted_by)
SELECT uuidv7(), tenant, i.id, warehouse_id, 'Receipt', 10000000, 'Receipt', 'RCPT-00001', at, 'history'
FROM item i JOIN company USING (tenant) JOIN receipt r USING (tenant);

-- Orders spread evenly over the whole of last year, in the order of their numbers, so that the history is the same on
-- every day of a year. The invoices of the test start the series of this year.
CREATE TEMP TABLE doc AS
SELECT c.tenant, n, uuidv7() AS order_id, uuidv7() AS shipment_id, uuidv7() AS invoice_id, warehouse_id,
       lpad(n::text, 5, '0') AS no, cu.id AS customer_id, cu.name AS customer_name, cu.tax_id AS customer_tax_id,
       cu.registration_no AS customer_registration_no, c.name AS seller_name, c.tax_id AS seller_tax_id, c.registration_no AS seller_registration_no,
       date_trunc('year', now()) - interval '1 year' + interval '364 days' * n / (:orders / 2) AS at
FROM company c CROSS JOIN generate_series(1, :orders / 2) AS n
JOIN customer cu ON cu.tenant = c.tenant AND cu.k = n % 1000
ORDER BY n, c.tenant;

CREATE TEMP TABLE doc_line AS
SELECT d.tenant, d.n, line_no, uuidv7() AS id, uuidv7() AS invoice_line_id, i.id AS item_id, i.sku, i.name AS item_name,
       (1 + d.n % 5)::numeric AS quantity, i.price, (1 + d.n % 5) * i.price AS net, (1 + d.n % 5) * i.price * 0.2 AS vat
FROM doc d CROSS JOIN generate_series(1, 2) AS line_no
JOIN item i ON i.tenant = d.tenant AND i.k = (d.n + (line_no - 1) * 7) % 200
ORDER BY d.n, d.tenant, line_no;

CREATE TEMP TABLE doc_total AS SELECT tenant, n, sum(net) AS net, sum(vat) AS vat FROM doc_line GROUP BY tenant, n;
CREATE INDEX ON doc (tenant, n);
ANALYZE doc, doc_line, doc_total;

INSERT INTO sales.sales_orders (id, tenant_id, no, customer_id, customer_name, customer_tax_id, customer_registration_no, customer_address,
  customer_postal_code, customer_city, warehouse_id, status, order_date, created_at, updated_at, net_amount, vat_amount, gross_amount)
SELECT order_id, tenant, 'SO-' || no, customer_id, customer_name, customer_tax_id, customer_registration_no, 'Bulevar 1', '21000', 'Novi Sad',
  warehouse_id, 'Invoiced', at::date, at, at, net, vat, net + vat
FROM doc JOIN doc_total USING (tenant, n) ORDER BY n;

INSERT INTO sales.sales_order_lines (id, tenant_id, order_id, line_no, item_id, sku, item_name, quantity, unit_price, vat_rate, vat_percent,
  net_amount, vat_amount, gross_amount, quantity_shipped, quantity_invoiced, unit_of_measure_code, unit_of_measure_official_code)
SELECT l.id, tenant, order_id, line_no, item_id, sku, item_name, quantity, price, 'Standard', 20, net, vat, net + vat, quantity, quantity, 'PCS', 'H87'
FROM doc_line l JOIN doc USING (tenant, n) ORDER BY n;

INSERT INTO sales.posted_shipments (id, tenant_id, no, sales_order_id, sales_order_no, customer_id, customer_name, customer_tax_id, customer_address,
  customer_postal_code, customer_city, warehouse_id, posted_at, posted_by)
SELECT shipment_id, tenant, 'SHIP-' || no, order_id, 'SO-' || no, customer_id, customer_name, customer_tax_id, 'Bulevar 1', '21000', 'Novi Sad',
  warehouse_id, at, 'history'
FROM doc ORDER BY n;

INSERT INTO sales.posted_shipment_lines (id, tenant_id, shipment_id, line_no, sales_order_line_id, item_id, sku, item_name, quantity)
SELECT uuidv7(), tenant, shipment_id, line_no, l.id, item_id, sku, item_name, quantity FROM doc_line l JOIN doc USING (tenant, n) ORDER BY n;

INSERT INTO inventory.inventory_ledger_entries (id, tenant_id, item_id, warehouse_id, entry_type, quantity, document_type, document_no, posted_at, posted_by)
SELECT uuidv7(), tenant, item_id, warehouse_id, 'Shipment', -quantity, 'Shipment', 'SHIP-' || no, at, 'history' FROM doc_line JOIN doc USING (tenant, n) ORDER BY n;

INSERT INTO inventory.inventory_balances (tenant_id, item_id, warehouse_id, on_hand, reserved)
SELECT tenant_id, item_id, warehouse_id, sum(quantity), 0 FROM inventory.inventory_ledger_entries GROUP BY tenant_id, item_id, warehouse_id;

INSERT INTO invoicing.posted_invoices (id, tenant_id, no, posting_date, due_date, sales_order_id, sales_order_no, seller_name, seller_tax_id,
  seller_registration_no, seller_address, seller_postal_code, seller_city, customer_id, customer_name, customer_tax_id, customer_registration_no,
  customer_address, customer_postal_code, customer_city, net_amount, vat_amount, gross_amount, posted_at, posted_by)
SELECT invoice_id, tenant, 'INV-' || to_char(at, 'YY') || '-' || no, at::date, at::date, order_id, 'SO-' || no, seller_name, seller_tax_id,
  seller_registration_no, 'Ulica 1', '11000', 'Beograd', customer_id, customer_name, customer_tax_id, customer_registration_no,
  'Bulevar 1', '21000', 'Novi Sad', net, vat, net + vat, at, 'history'
FROM doc JOIN doc_total USING (tenant, n) ORDER BY n;

INSERT INTO invoicing.posted_invoice_lines (id, tenant_id, invoice_id, line_no, sales_order_line_id, item_id, sku, item_name, quantity, unit_price,
  vat_rate, vat_percent, net_amount, unit_of_measure_code, unit_of_measure_official_code)
SELECT invoice_line_id, tenant, invoice_id, line_no, l.id, item_id, sku, item_name, quantity, price, 'Standard', 20, net, 'PCS', 'H87'
FROM doc_line l JOIN doc USING (tenant, n) ORDER BY n;

INSERT INTO invoicing.posted_invoice_vat_amounts (invoice_id, vat_rate, vat_percent, tenant_id, net_amount, vat_amount)
SELECT invoice_id, 'Standard', 20, tenant, net, vat FROM doc JOIN doc_total USING (tenant, n) ORDER BY n;

INSERT INTO invoicing.posted_invoice_line_shipments (invoice_line_id, shipment_id, tenant_id, shipment_no, shipped_at, quantity)
SELECT invoice_line_id, shipment_id, tenant, 'SHIP-' || no, at, quantity FROM doc_line JOIN doc USING (tenant, n) ORDER BY n;

INSERT INTO invoicing.e_invoice_submissions (id, invoice_id, tenant_id, invoice_no, status, request_id, request_may_have_arrived, sales_invoice_id,
  requested_by, created_at, updated_at, last_request_at, kind)
SELECT invoice_id, invoice_id, tenant, 'INV-' || to_char(at, 'YY') || '-' || no, 'Accepted', gen_random_uuid(), true, 1000000000 + n,
  'history', at, at, at, 'Invoice'
FROM doc ORDER BY n;

INSERT INTO invoicing.e_invoice_attempts (id, tenant_id, submission_id, request_id, requested_by, outcome, http_status, started_at, ended_at)
SELECT uuidv7(), tenant_id, id, request_id, 'history', 'Sent', 200, created_at, created_at FROM invoicing.e_invoice_submissions;

INSERT INTO platform.number_series (tenant_id, code, year, prefix, digits, last_no, updated_at)
SELECT tenant, code, CASE code WHEN 'INV' THEN extract(year FROM now())::int - 1 ELSE 0 END, code || '-', 5, last_no, now()
FROM company CROSS JOIN (VALUES ('CUST', 1000), ('RCPT', 1), ('SO', :orders / 2), ('SHIP', :orders / 2), ('INV', :orders / 2)) AS s (code, last_no);

DELETE FROM platform.audit_settings;

COMMIT;
VACUUM ANALYZE;
-- Written to disk now. Otherwise PostgreSQL does it during the first minutes of the test and slows them down.
CHECKPOINT;
SELECT count(*) AS orders, pg_size_pretty(pg_database_size(current_database())) AS database FROM sales.sales_orders;
