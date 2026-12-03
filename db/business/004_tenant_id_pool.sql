-- Business database · pool of tenant IDs (tier 4, customer hosted)
-- A customer-hosted deployment creates organizations without asking Yalo each time. The catalog gave its
-- cell a LEASE: a pack of IDs that nobody else can use. They live here, and creating an organization takes
-- the next one. The application never lets the identity column of the organizations table generate an ID
-- (drop the identity: an insert that skips the pool then fails on a null ID instead of making a duplicate).
--
-- The table is in schema sec and has no tenant_id column: it belongs to the deployment, not to a tenant.

create table sec.tenant_id_pool (
    reserved_id bigint      primary key,
    leased_at   timestamptz not null default now(),
    used_at     timestamptz
);

-- Load IDs given by the catalog. Safe to repeat: an ID that is already here is ignored.
-- Returns how many were new.
create function sec.add_tenant_ids(p_ids bigint[]) returns int
language sql as $$
    with added as (
        insert into sec.tenant_id_pool (reserved_id)
        select distinct unnest(p_ids) on conflict do nothing
        returning 1
    )
    select count(*)::int from added
$$;

-- The next free ID, marked as used. Two requests at the same time never get the same one.
-- Fails with SQLSTATE YT001 when the pool is empty.
create function sec.take_tenant_id() returns bigint
language plpgsql as $$
declare v bigint;
begin
    select reserved_id into v
    from sec.tenant_id_pool
    where used_at is null
    order by reserved_id
    limit 1
    for update skip locked;

    if v is null then
        raise exception 'There are no tenant IDs left in the pool: ask for a new lease' using errcode = 'YT001';
    end if;

    update sec.tenant_id_pool set used_at = now() where reserved_id = v;
    return v;
end $$;

create function sec.tenant_id_pool_remaining() returns int
language sql stable as $$
    select count(*)::int from sec.tenant_id_pool where used_at is null
$$;

grant select, insert, update on sec.tenant_id_pool to app_business;
grant execute on function sec.add_tenant_ids(bigint[]), sec.take_tenant_id(), sec.tenant_id_pool_remaining() to app_business;
