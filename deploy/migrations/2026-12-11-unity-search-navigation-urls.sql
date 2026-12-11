-- -----------------------------------------------------------------------------
-- Fix UnitySearch navigation_href values that point at routes deleted by the
-- "P0.0 Drop legacy Web shell projects" commit (b891188d). Those old prefixes
-- (/gl, /ar, /ap, /documents/source-browser, /transactions, /company/*-setup)
-- no longer match any Blazor page, so clicking a search result landed on the
-- 404 "Page not found" shell. The projection code (PostgreSqlUnitySearchProjectionStore)
-- was corrected in the same change; this migration repairs rows already
-- materialized in search_documents so navigation is correct immediately,
-- without waiting for the 5-minute projection refresh.
--
-- Rows are matched on navigation_href only (exact or prefix), scoped by
-- entity_type where the same href maps to different targets for different
-- entity kinds. The projection is rebuilt delete-all + re-insert on the next
-- search after deploy, so any stale source_id for static (jump_to / report)
-- rows is harmless.
-- -----------------------------------------------------------------------------

-- 1. journal_entry detail rows: /gl/journal-entry/review/{id} -> /journal-entry/review/{id}
update search_documents
   set navigation_href = regexp_replace(navigation_href, '^/gl/journal-entry/review/', '/journal-entry/review/')
 where entity_type = 'journal_entry'
   and navigation_href like '/gl/journal-entry/review/%';

-- 2. account rows: /gl/journal-entries -> /chart-of-accounts
update search_documents
   set navigation_href = '/chart-of-accounts'
 where entity_type = 'account'
   and navigation_href = '/gl/journal-entries';

-- 3. customer rows: /documents/source-browser?counterpartyRole=customer&counterpartyId={id}
--    -> /customers/{id}
update search_documents
   set navigation_href = regexp_replace(navigation_href, '^/documents/source-browser\?counterpartyRole=customer&counterpartyId=', '/customers/')
 where entity_type = 'customer'
   and navigation_href like '/documents/source-browser?counterpartyRole=customer&counterpartyId=%';

-- 4. vendor rows: /documents/source-browser?counterpartyRole=vendor&counterpartyId={id}
--    -> /vendors/{id}
update search_documents
   set navigation_href = regexp_replace(navigation_href, '^/documents/source-browser\?counterpartyRole=vendor&counterpartyId=', '/vendors/')
 where entity_type = 'vendor'
   and navigation_href like '/documents/source-browser?counterpartyRole=vendor&counterpartyId=%';

-- 5. product_service rows: /company/product-service-setup -> /items
update search_documents
   set navigation_href = '/items'
 where entity_type = 'product_service'
   and navigation_href = '/company/product-service-setup';

-- 6. warehouse rows: /company/inventory-foundation -> /company/warehouses
update search_documents
   set navigation_href = '/company/warehouses'
 where entity_type = 'warehouse'
   and navigation_href = '/company/inventory-foundation';

-- 7. static jump_to rows (entity_type = 'jump_to')
--    Journal Entries: /gl/journal-entries -> /journal-entry
update search_documents
   set navigation_href = '/journal-entry'
 where entity_type = 'jump_to'
   and navigation_href = '/gl/journal-entries';

--    Quote / Sales Order / Invoice / PO / Bill pipelines
update search_documents
   set navigation_href = '/quotes'
 where entity_type = 'jump_to'
   and navigation_href like '/documents/source-browser?sourceType=quote%';

update search_documents
   set navigation_href = '/sales-orders'
 where entity_type = 'jump_to'
   and navigation_href like '/documents/source-browser?sourceType=sales_order%';

update search_documents
   set navigation_href = '/invoices'
 where entity_type = 'jump_to'
   and navigation_href like '/documents/source-browser?sourceType=invoice%';

update search_documents
   set navigation_href = '/purchase-orders'
 where entity_type = 'jump_to'
   and navigation_href like '/documents/source-browser?sourceType=purchase_order%';

update search_documents
   set navigation_href = '/bills'
 where entity_type = 'jump_to'
   and navigation_href like '/documents/source-browser?sourceType=bill%';

--    AR / AP settlement entries
update search_documents
   set navigation_href = '/receive-payment'
 where entity_type = 'jump_to'
   and navigation_href = '/ar/receive-payment';

update search_documents
   set navigation_href = '/credit-memos'
 where entity_type = 'jump_to'
   and navigation_href = '/ar/credit-application';

update search_documents
   set navigation_href = '/pay-bills'
 where entity_type = 'jump_to'
   and navigation_href = '/ap/pay-bill';

update search_documents
   set navigation_href = '/vendor-credits'
 where entity_type = 'jump_to'
   and navigation_href = '/ap/vendor-credit-application';

--    Setup / catalog entries
update search_documents
   set navigation_href = '/items'
 where entity_type = 'jump_to'
   and navigation_href = '/company/product-service-setup';

update search_documents
   set navigation_href = '/company/warehouses'
 where entity_type = 'jump_to'
   and navigation_href = '/company/inventory-foundation';

-- 8. static report rows (entity_type = 'report')
update search_documents
   set navigation_href = '/reports/ar-aging-summary'
 where entity_type = 'report'
   and navigation_href = '/ar/aging';

update search_documents
   set navigation_href = '/reports/ap-aging-summary'
 where entity_type = 'report'
   and navigation_href = '/ap/aging';

-- 9. Rows whose target page was deleted with no equivalent route in the
--    current shell. Keep the projection clean: drop them rather than leave
--    a search result that dead-ends on 404.
delete from search_documents
 where entity_type = 'jump_to'
   and navigation_href = '/company/customer-vendor-setup';

delete from search_documents
 where entity_type = 'report'
   and navigation_href = '/transactions';
