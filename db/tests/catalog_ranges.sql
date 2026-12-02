-- Tests of the tenant ID ranges. Run on a catalog database with db/catalog/*.sql applied.
\set ON_ERROR_STOP on

create function pg_temp.expect_error(p_sql text, p_fragment text) returns void language plpgsql as $$
begin
    execute p_sql;
    raise exception 'FAILED: expected an error containing "%" from: %', p_fragment, p_sql;
exception when others then
    if sqlerrm like 'FAILED:%' then raise; end if;
    if position(p_fragment in sqlerrm) = 0 then
        raise exception 'FAILED: wrong error for %: %', p_sql, sqlerrm;
    end if;
end $$;

insert into catalog.cells values ('central', 'Shared', 'http://c'), ('customer_a', 'Customer A', 'http://a'), ('customer_b', 'Customer B', 'http://b');
insert into catalog.databases values
    ('shared', 'central', 'Shared', 'BusinessShared', null),
    ('a_main', 'customer_a', 'A', 'BusinessA', null),
    ('b_main', 'customer_b', 'B', 'BusinessB', null);

-- a tenant of the shared cell exists before any reservation
insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (5617, 'Shared tenant', 1, 'shared', 'pro');

select catalog.reserve_tenant_ids('customer_a', 8000, 8999, 'Customer A');

-- ranges never overlap, not even between cells
select pg_temp.expect_error($$select catalog.reserve_tenant_ids('customer_b', 8500, 9500)$$, 'conflicting key value violates exclusion constraint');
-- a range cannot cover a tenant that another cell already uses
select pg_temp.expect_error($$select catalog.reserve_tenant_ids('customer_b', 5000, 6000)$$, 'already uses an ID');

-- inside its range: ok
insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (8001, 'A downtown', 4, 'a_main', 'pro');
-- an ID reserved for customer A cannot live in another cell
select pg_temp.expect_error($$insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (8002, 'x', 1, 'shared', 'pro')$$, 'reserved for another cell');
select pg_temp.expect_error($$insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (8003, 'x', 4, 'b_main', 'pro')$$, 'reserved for another cell');
-- a cell with ranges cannot hold IDs outside them
select pg_temp.expect_error($$insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (5700, 'x', 4, 'a_main', 'pro')$$, 'outside the ranges reserved');
-- moving a tenant to another cell is checked too
select pg_temp.expect_error($$update catalog.tenants set database_id = 'a_main' where tenant_id = 5617$$, 'outside the ranges reserved');
-- the shared cell keeps working for IDs that are not reserved
insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (5618, 'Another shared tenant', 1, 'shared', 'basic');

-- every change was audited
do $$ begin
    if (select count(*) from catalog.audit_log where table_name = 'tenant_id_ranges') <> 1 then
        raise exception 'FAILED: the reservation was not audited';
    end if;
end $$;

\echo catalog_ranges: OK
