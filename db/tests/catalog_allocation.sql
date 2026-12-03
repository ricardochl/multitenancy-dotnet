-- Tests of the ID allocation. Run on a catalog database with db/catalog/*.sql applied.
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

-- IDs are unique and increasing; the ones already in use are skipped
select setval('catalog.tenant_id_seq', 10000, false);
insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (10001, 'Already there', 1, 'shared', 'pro');
do $$
declare a bigint; b bigint; c bigint;
begin
    a := catalog.next_tenant_id();   -- 10000
    b := catalog.next_tenant_id();   -- 10001 is a tenant: skipped, 10002
    c := catalog.next_tenant_id();
    if a <> 10000 or b <> 10002 or c <> 10003 then
        raise exception 'FAILED: next_tenant_id returned %, %, %', a, b, c;
    end if;
end $$;

-- a lease registers the IDs to one cell
select catalog.lease_tenant_ids('customer_a', 5);
do $$ begin
    if (select count(*) from catalog.tenant_id_leases where cell_id = 'customer_a') <> 5 then
        raise exception 'FAILED: the lease was not registered';
    end if;
    if (select count(distinct tenant_id) from catalog.tenant_id_leases) <> 5 then
        raise exception 'FAILED: leased IDs are not unique';
    end if;
end $$;

-- two leases never share an ID
select catalog.lease_tenant_ids('customer_b', 5);
do $$ begin
    if (select count(distinct tenant_id) from catalog.tenant_id_leases) <> 10 then
        raise exception 'FAILED: two leases share an ID';
    end if;
end $$;

-- a leased ID cannot be used by another cell
select pg_temp.expect_error(
    format($q$insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values (%s, 'x', 1, 'shared', 'pro')$q$,
           (select min(tenant_id) from catalog.tenant_id_leases where cell_id = 'customer_a')),
    'leased to another cell');
-- the owner cell can
insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
    select tenant_id, 'Customer A org', 4, 'a_main', 'pro' from catalog.tenant_id_leases where cell_id = 'customer_a' order by 1 limit 1;

-- a lease for an unknown cell or of a silly size is refused
select pg_temp.expect_error($$select catalog.lease_tenant_ids('nobody', 3)$$, 'does not exist');
select pg_temp.expect_error($$select catalog.lease_tenant_ids('customer_a', 0)$$, 'between 1 and 10000');

-- IDs inside a hand-reserved range are skipped too
select catalog.reserve_tenant_ids('customer_b', 10020, 10029, 'manual');
select setval('catalog.tenant_id_seq', 10020, false);
do $$ begin
    if catalog.next_tenant_id() <> 10030 then
        raise exception 'FAILED: next_tenant_id returned an ID inside a reserved range';
    end if;
end $$;

-- the allocator role can hand out IDs and nothing else
set role catalog_allocator;
select catalog.next_tenant_id();
select pg_temp.expect_error($$select * from catalog.tenants$$, 'permission denied');
select pg_temp.expect_error($$insert into catalog.tenant_id_leases (tenant_id, cell_id) values (1, 'central')$$, 'permission denied');
reset role;

-- the leases were audited
do $$ begin
    if (select count(*) from catalog.audit_log where table_name = 'tenant_id_leases') <> 10 then
        raise exception 'FAILED: leases were not audited';
    end if;
end $$;

\echo catalog_allocation: OK
