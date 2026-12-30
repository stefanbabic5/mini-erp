-- Is the data still right after the load? One row for each check, with the number of rows that break it. Fails if any does.

CREATE TEMP TABLE result AS
WITH ledger AS (
  SELECT tenant_id, item_id, warehouse_id, sum(quantity) AS quantity FROM inventory.inventory_ledger_entries GROUP BY 1, 2, 3
), reserved AS (
  SELECT tenant_id, item_id, warehouse_id, sum(quantity) AS quantity FROM inventory.reservations GROUP BY 1, 2, 3
), shipped AS (
  SELECT sales_order_line_id AS id, sum(quantity) AS quantity FROM sales.posted_shipment_lines GROUP BY 1
), invoiced AS (
  SELECT sales_order_line_id AS id, sum(quantity) AS quantity FROM invoicing.posted_invoice_lines GROUP BY 1
), invoice_numbers AS (
  SELECT s.tenant_id, s.last_no, count(i.id) AS documents, count(DISTINCT i.no) AS numbers,
         count(*) FILTER (WHERE split_part(i.no, '-', 3)::bigint NOT BETWEEN 1 AND s.last_no) AS outside
  FROM platform.number_series s
  LEFT JOIN invoicing.posted_invoices i ON i.tenant_id = s.tenant_id AND extract(year FROM i.posting_date) = s.year
  WHERE s.code = 'INV' GROUP BY s.tenant_id, s.year, s.last_no
)
SELECT 1 AS nr, 'Stock or what is available of it is negative' AS broken_rule, count(*) AS rows
  FROM inventory.inventory_balances WHERE on_hand < 0 OR reserved < 0 OR reserved > on_hand
UNION ALL SELECT 2, 'A balance is not the sum of its ledger entries', count(*)
  FROM inventory.inventory_balances b FULL JOIN ledger l USING (tenant_id, item_id, warehouse_id) WHERE b.on_hand IS DISTINCT FROM l.quantity
UNION ALL SELECT 3, 'The reserved quantity is not the sum of the reservations', count(*)
  FROM inventory.inventory_balances b FULL JOIN reserved r USING (tenant_id, item_id, warehouse_id) WHERE coalesce(b.reserved, -1) <> coalesce(r.quantity, 0)
UNION ALL SELECT 4, 'An order line was not shipped as its shipments say', count(*)
  FROM sales.sales_order_lines o LEFT JOIN shipped s USING (id) WHERE o.quantity_shipped <> coalesce(s.quantity, 0)
UNION ALL SELECT 5, 'An order line was not invoiced as its invoices say', count(*)
  FROM sales.sales_order_lines o LEFT JOIN invoiced i USING (id) WHERE o.quantity_invoiced <> coalesce(i.quantity, 0)
UNION ALL SELECT 6, 'Invoice numbers have a gap or a duplicate', count(*)
  FROM invoice_numbers WHERE documents <> last_no OR numbers <> last_no OR outside > 0
UNION ALL SELECT 7, 'An outbox message failed', count(*) FROM platform.outbox_messages WHERE failed_at IS NOT NULL;

SELECT * FROM result ORDER BY nr;
SELECT count(*) FILTER (WHERE posted_by <> 'history') AS invoices_of_the_test, count(*) AS invoices FROM invoicing.posted_invoices;
SELECT count(*) AS documents_waiting_for_the_e_invoice_system FROM platform.outbox_messages WHERE processed_at IS NULL AND type = 'invoicing.submit-e-invoice';

DO $$ BEGIN
  IF EXISTS (SELECT FROM result WHERE rows > 0) THEN RAISE EXCEPTION 'The data is wrong, see the table above.'; END IF;
END $$;
