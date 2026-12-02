-- Tests of row-level security and of the security checks. Run on a business database with
-- db/business/*.sql applied, as a superuser (the role that applies migrations).
\set ON_ERROR_STOP on

insert into sales (tenant_id, description, amount) values (1, 'a', 1), (1, 'b', 2), (2, 'c', 3);

-- ── 1. A correct database has no gaps ─────────────────────────────────────────
do $$ begin
    if exists (select 1 from sec.security_gaps) then
        raise exception 'FAILED: a clean database must have no gaps: %', (select string_agg(kind || ':' || object_name, ', ') from sec.security_gaps);
    end if;
end $$;

-- ── 2. Isolation as the application role ──────────────────────────────────────
do $$
declare n int;
begin
    set local role app_business;

    select count(*) into n from sales;
    if n <> 0 then raise exception 'FAILED: no tenant must mean no rows, got %', n; end if;

    perform set_config('app.tenant_id', '1', true);
    select count(*) into n from sales;
    if n <> 2 then raise exception 'FAILED: tenant 1 must see 2 rows, got %', n; end if;
    select count(*) into n from sales where tenant_id = 2;
    if n <> 0 then raise exception 'FAILED: tenant 1 must not see tenant 2'; end if;

    begin
        insert into sales (tenant_id, description, amount) values (2, 'x', 1);
        raise exception 'FAILED: tenant 1 inserted a row of tenant 2';
    exception when insufficient_privilege then null;
    end;

    begin
        update sales set tenant_id = 2 where tenant_id = 1;
        raise exception 'FAILED: tenant 1 moved its rows to tenant 2';
    exception when insufficient_privilege then null;
    end;

    -- a new tenant on the same session replaces the old one: nothing is inherited
    perform set_config('app.tenant_id', '2', true);
    select count(*) into n from sales;
    if n <> 1 then raise exception 'FAILED: tenant 2 must see 1 row, got %', n; end if;

    -- an empty tenant (a connection that was reset) fails closed
    perform set_config('app.tenant_id', '', true);
    select count(*) into n from sales;
    if n <> 0 then raise exception 'FAILED: an empty tenant must see nothing, got %', n; end if;

    reset role;
end $$;

-- ── 3. SECURITY DEFINER: who owns the function decides ────────────────────────
-- Owned by a superuser (what a migration creates by default): bypasses RLS. The check must flag it.
create function public.count_all_sales() returns bigint language sql security definer as
    $$ select count(*) from public.sales $$;
grant execute on function public.count_all_sales() to app_business;

do $$
declare n bigint;
begin
    set local role app_business;
    perform set_config('app.tenant_id', '1', true);
    select public.count_all_sales() into n;
    reset role;
    if n <> 3 then raise exception 'FAILED: the superuser-owned definer function should leak (got %): the test premise is wrong', n; end if;
    if (select count(*) from sec.security_gaps where kind = 'definer_function' and object_name = 'public.count_all_sales') <> 1 then
        raise exception 'FAILED: the leaking definer function was not flagged';
    end if;
end $$;

-- Fix: an owner that does not bypass RLS, and a fixed search_path. Now the function is filtered.
do $$ begin
    if not exists (select from pg_roles where rolname = 'fn_owner') then create role fn_owner nobypassrls; end if;
end $$;
grant select on sales to fn_owner;
grant usage on schema public, sec to fn_owner;
grant execute on function sec.current_tenant() to fn_owner;
alter function public.count_all_sales() owner to fn_owner;
alter function public.count_all_sales() set search_path = public, pg_temp;

do $$
declare n bigint;
begin
    set local role app_business;
    perform set_config('app.tenant_id', '1', true);
    select public.count_all_sales() into n;
    reset role;
    if n <> 2 then raise exception 'FAILED: the fixed definer function must be filtered (got %)', n; end if;
    if exists (select 1 from sec.security_gaps where kind = 'definer_function') then
        raise exception 'FAILED: the fixed definer function is still flagged';
    end if;
end $$;

-- FORCE row level security also protects a definer function owned by the TABLE OWNER.
-- Without FORCE the owner is exempt and the function leaks; with FORCE it is filtered.
do $$ begin
    if not exists (select from pg_roles where rolname = 'schema_owner') then create role schema_owner nobypassrls; end if;
end $$;
grant create, usage on schema public to schema_owner;
grant usage on schema sec to schema_owner;
grant execute on function sec.current_tenant() to schema_owner;

set role schema_owner;
create table owned_items (id serial primary key, tenant_id bigint not null, name text);
alter table owned_items enable row level security;     -- NOT forced yet
create policy tenant_isolation on owned_items
    using (tenant_id = sec.current_tenant()) with check (tenant_id = sec.current_tenant());
create function public.count_owned() returns bigint language sql security definer
    set search_path = public, pg_temp as $$ select count(*) from owned_items $$;
insert into owned_items (tenant_id, name) values (1, 'a'), (2, 'b');
reset role;
grant execute on function public.count_owned() to app_business;

do $$
declare n bigint;
begin
    set local role app_business;
    perform set_config('app.tenant_id', '1', true);
    select public.count_owned() into n;
    reset role;
    if n <> 2 then raise exception 'FAILED: without FORCE the owner is exempt, so the function should see both rows (got %)', n; end if;
    if (select count(*) from sec.security_gaps where kind = 'rls' and object_name = 'owned_items') <> 1 then
        raise exception 'FAILED: a table with RLS but not forced was not flagged';
    end if;
end $$;

alter table owned_items force row level security;

do $$
declare n bigint;
begin
    set local role app_business;
    perform set_config('app.tenant_id', '1', true);
    select public.count_owned() into n;
    reset role;
    if n <> 1 then raise exception 'FAILED: with FORCE the definer function must be filtered (got %)', n; end if;
    if exists (select 1 from sec.security_gaps) then
        raise exception 'FAILED: unexpected gaps: %', (select string_agg(kind || ':' || object_name, ', ') from sec.security_gaps);
    end if;
end $$;

-- ── 4. Views ──────────────────────────────────────────────────────────────────
create view public.all_sales as select * from sales;           -- owned by the superuser
do $$ begin
    if (select count(*) from sec.security_gaps where kind = 'view' and object_name = 'public.all_sales') <> 1 then
        raise exception 'FAILED: a view owned by a superuser was not flagged';
    end if;
end $$;
alter view public.all_sales set (security_invoker = true);
do $$ begin
    if exists (select 1 from sec.security_gaps where kind = 'view') then
        raise exception 'FAILED: a security_invoker view must not be flagged';
    end if;
end $$;
drop view public.all_sales;

-- ── 5. Materialized views ─────────────────────────────────────────────────────
create materialized view public.sales_totals as select tenant_id, sum(amount) as total from sales group by tenant_id;
do $$ begin
    if (select count(*) from sec.security_gaps where kind = 'materialized_view') <> 1 then
        raise exception 'FAILED: a materialized view was not flagged';
    end if;
end $$;
drop materialized view public.sales_totals;

-- ── 6. Foreign keys must include tenant_id ────────────────────────────────────
create table orders (id bigint primary key, tenant_id bigint not null);
create table order_lines (id bigint primary key, tenant_id bigint not null, order_id bigint not null references orders (id));
select * from sec.apply_tenant_isolation('public', array['orders', 'order_lines']);
do $$ begin
    if (select count(*) from sec.security_gaps where kind = 'foreign_key') <> 1 then
        raise exception 'FAILED: a foreign key without tenant_id was not flagged';
    end if;
end $$;
alter table order_lines drop constraint order_lines_order_id_fkey;
alter table orders add unique (tenant_id, id);
alter table order_lines add foreign key (tenant_id, order_id) references orders (tenant_id, id);
do $$ begin
    if exists (select 1 from sec.security_gaps where kind = 'foreign_key') then
        raise exception 'FAILED: a composite foreign key must not be flagged';
    end if;
end $$;
drop table order_lines, orders;

-- ── 7. The application role must not own tables or bypass RLS ─────────────────
alter table sales owner to app_business;
do $$ begin
    if (select count(*) from sec.security_gaps where kind = 'ownership') <> 1 then
        raise exception 'FAILED: a table owned by app_business was not flagged';
    end if;
end $$;
alter table sales owner to current_user;
alter role app_business bypassrls;
do $$ begin
    if (select count(*) from sec.security_gaps where kind = 'ownership') <> 1 then
        raise exception 'FAILED: app_business with BYPASSRLS was not flagged';
    end if;
end $$;
alter role app_business nobypassrls;

do $$ begin
    if exists (select 1 from sec.security_gaps) then
        raise exception 'FAILED: the database should be clean again: %', (select string_agg(kind || ':' || object_name, ', ') from sec.security_gaps);
    end if;
end $$;

\echo business_security: OK
