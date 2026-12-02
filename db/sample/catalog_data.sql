-- Sample data for the catalog database.
select set_config('app.user_id', 'admin@example.com', false);

insert into catalog.cells values
    ('central', 'Shared infrastructure',                          'http://localhost:5080'),
    ('bodega',  'Dedicated infrastructure of a warehouse chain',  'http://localhost:5081');

insert into catalog.databases values
    ('shared',        'central', 'Shared database (tier 1)',              'BusinessShared',      null),
    ('dedicated_7001','central', 'Dedicated database of Restaurant Group', 'BusinessDedicated7001', null),
    ('bodega_main',   'bodega',  'Main database of the warehouse chain',   'BusinessTier3',         null);

-- IDs 6000-6999 belong to the warehouse chain's cell: nobody else can create a tenant in that range.
select catalog.reserve_tenant_ids('bodega', 6000, 6999, 'Warehouse chain');

insert into catalog.tenants (tenant_id, name, tier, status, database_id, plan) values
    (5617, 'Fogon Grill',        1, 'active',    'shared',         'pro'),
    (4100, 'Corner Store',       1, 'active',    'shared',         'basic'),
    (7001, 'Restaurant Group',   2, 'active',    'dedicated_7001', 'pro'),
    (9999, 'Suspended Customer', 1, 'suspended', 'shared',         'basic'),
    (6001, 'Bodega Centro',      3, 'active',    'bodega_main',    'pro'),
    (6002, 'Bodega Norte',       3, 'active',    'bodega_main',    'basic');

select catalog.flag_create('new_cash_close', 'New cash register closing flow', 'pos-team', '2027-03-31');
select catalog.flag_set_percentage('new_cash_close', 10::smallint);
select catalog.flag_override('new_cash_close', 5617, true,  'Pilot');
select catalog.flag_override('new_cash_close', 7001, false, 'Wait until the pilot ends');

select catalog.flag_create('ai_chat', 'AI chat in the back office', 'backoffice-team');
select catalog.flag_set_targets('ai_chat', '{}'::smallint[], '{pro}'::text[]);
