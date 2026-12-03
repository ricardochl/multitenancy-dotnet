-- Catalog database · tenant ID allocation
-- One source for every tenant ID, at every tier: the central sequence.
--   Tiers 1, 2 and 3 ask for the next ID when they create an organization (next_tenant_id).
--   Tier 4 (customer hosted) cannot ask on every sign-up, so it keeps a LEASE: a pack of IDs the
--   catalog gave to its cell in advance (lease_tenant_ids). The deployment spends them locally and
--   asks for another pack when the stock runs low.
-- Because every ID comes from the same sequence, two organizations can never get the same one, and an
-- organization keeps its ID when it moves to another cell: only its row changes cell.
--
-- The ranges of 003 stay for blocks that were reserved by hand. They are no longer the way to
-- get an ID, and a cell is no longer limited to its ranges.

-- The sequence starts above every ID in use. Raise START in a real catalog: for example, the highest
-- organization ID of production plus a safety margin.
create sequence catalog.tenant_id_seq as bigint minvalue 1 start 10000;

create table catalog.tenant_id_leases (
    tenant_id bigint      primary key,
    cell_id   text        not null references catalog.cells,
    leased_at timestamptz not null default now(),
    leased_by text        not null default coalesce(nullif(current_setting('app.user_id', true), ''), session_user)
);
create index on catalog.tenant_id_leases (cell_id);

create trigger audit after insert or update or delete on catalog.tenant_id_leases
    for each row execute function catalog.on_change();

-- Next free ID. It skips IDs that are already a tenant, inside a reserved range or leased
-- (they can exist if the sequence was started too low or IDs were loaded by hand).
create function catalog.next_tenant_id() returns bigint
language plpgsql security definer set search_path = catalog, pg_temp as $$
declare v bigint;
begin
    loop
        v := nextval('catalog.tenant_id_seq');
        exit when not exists (select 1 from catalog.tenants where tenant_id = v)
              and not exists (select 1 from catalog.tenant_id_ranges where v between id_from and id_to)
              and not exists (select 1 from catalog.tenant_id_leases where tenant_id = v);
    end loop;
    return v;
end $$;

-- Give a cell a pack of IDs. They are registered to that cell and nobody else can use them.
create function catalog.lease_tenant_ids(p_cell_id text, p_count int) returns setof bigint
language plpgsql security definer set search_path = catalog, pg_temp as $$
declare v bigint;
begin
    if p_count < 1 or p_count > 10000 then
        raise exception 'A lease is between 1 and 10000 IDs (asked %)', p_count;
    end if;
    if not exists (select 1 from catalog.cells where cell_id = p_cell_id) then
        raise exception 'Cell % does not exist', p_cell_id;
    end if;
    for i in 1..p_count loop
        v := catalog.next_tenant_id();
        insert into catalog.tenant_id_leases (tenant_id, cell_id) values (v, p_cell_id);
        return next v;
    end loop;
end $$;

-- A tenant cannot use an ID reserved or leased for another cell. A cell can hold any other ID,
-- so an organization that moves to it keeps its own.
create or replace function catalog.check_tenant_id_range() returns trigger
language plpgsql as $$
declare v_cell text;
begin
    select cell_id into v_cell from catalog.databases where database_id = new.database_id;

    if exists (select 1 from catalog.tenant_id_ranges r
               where new.tenant_id between r.id_from and r.id_to and r.cell_id <> v_cell) then
        raise exception 'Tenant ID % is reserved for another cell (not %)', new.tenant_id, v_cell;
    end if;

    if exists (select 1 from catalog.tenant_id_leases l
               where l.tenant_id = new.tenant_id and l.cell_id <> v_cell) then
        raise exception 'Tenant ID % is leased to another cell (not %)', new.tenant_id, v_cell;
    end if;

    return new;
end $$;

grant select on catalog.tenant_id_leases to catalog_reader;

-- Role of the service that hands out IDs. It cannot read or change anything else in the catalog:
-- the two functions above are SECURITY DEFINER (with a fixed search_path) and are all it may run.
do $$ begin
    if not exists (select from pg_roles where rolname = 'catalog_allocator') then
        create role catalog_allocator login password 'catalog_allocator';
    end if;
end $$;
grant usage on schema catalog to catalog_allocator;
revoke all on function catalog.next_tenant_id() from public;
revoke all on function catalog.lease_tenant_ids(text, int) from public;
grant execute on function catalog.next_tenant_id() to catalog_allocator;
grant execute on function catalog.lease_tenant_ids(text, int) to catalog_allocator;
