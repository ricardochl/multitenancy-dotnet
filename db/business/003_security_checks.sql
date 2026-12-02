-- Business database · checks that keep row-level security from being bypassed by accident.
-- Every view returns NO ROWS when the database is correct. Run them in the pipeline (see db/tests/run.sh)
-- and periodically in production, in every business database.
--
-- Why these exist: FORCE ROW LEVEL SECURITY makes the policy apply to the table owner too, so a
-- SECURITY DEFINER function or a view owned by a normal role is still filtered. What nothing can filter is a
-- superuser or a BYPASSRLS role, and migrations often run as one: any function or view they create inherits that.

-- SECURITY DEFINER functions that bypass RLS (owner is a superuser or BYPASSRLS) or that can be hijacked
-- through the search_path.
create or replace view sec.definer_gaps as
select n.nspname  as schema_name,
       p.proname  as function_name,
       r.rolname  as owner,
       (r.rolsuper or r.rolbypassrls) as owner_bypasses_rls,
       exists (select 1 from unnest(coalesce(p.proconfig, '{}')) c where c like 'search_path=%') as has_search_path
from pg_proc p
join pg_namespace n on n.oid = p.pronamespace
join pg_roles r on r.oid = p.proowner
where p.prosecdef
  and n.nspname not in ('pg_catalog', 'information_schema')
  and not exists (select 1 from pg_depend d where d.objid = p.oid and d.deptype = 'e')   -- not part of an extension
  and ((r.rolsuper or r.rolbypassrls)
       or not exists (select 1 from unnest(coalesce(p.proconfig, '{}')) c where c like 'search_path=%'));

-- Views that read business tables with the privileges of an owner that bypasses RLS.
-- Fix: create them with security_invoker = true (PostgreSQL 15+) or change their owner.
create or replace view sec.view_gaps as
select n.nspname as schema_name, c.relname as view_name, r.rolname as owner
from pg_class c
join pg_namespace n on n.oid = c.relnamespace
join pg_roles r on r.oid = c.relowner
where c.relkind = 'v'
  and n.nspname = 'public'
  and (r.rolsuper or r.rolbypassrls)
  and not coalesce(c.reloptions @> array['security_invoker=true'], false);

-- Materialized views have no RLS at all. Every one is listed: it must be empty, or reviewed and exposed
-- only through a view that filters by sec.current_tenant().
create or replace view sec.matview_gaps as
select n.nspname as schema_name, c.relname as view_name
from pg_class c
join pg_namespace n on n.oid = c.relnamespace
where c.relkind = 'm' and n.nspname = 'public';

-- Foreign keys between tenant tables that do not include tenant_id: a row of tenant A could point to a row
-- of tenant B. Fix: unique (tenant_id, id) on the parent and a composite foreign key.
create or replace view sec.fk_gaps as
select con.conrelid::regclass::text  as table_name,
       con.conname                   as constraint_name,
       con.confrelid::regclass::text as references_table
from pg_constraint con
where con.contype = 'f'
  and con.connamespace = 'public'::regnamespace
  and exists (select 1 from pg_attribute a where a.attrelid = con.conrelid  and a.attname = 'tenant_id' and not a.attisdropped)
  and exists (select 1 from pg_attribute a where a.attrelid = con.confrelid and a.attname = 'tenant_id' and not a.attisdropped)
  and not exists (select 1 from pg_attribute a
                  where a.attrelid = con.conrelid and a.attname = 'tenant_id' and a.attnum = any (con.conkey));

-- Objects owned by the application role (it would be exempt from RLS without FORCE and could change policies)
-- and an application role that bypasses RLS.
create or replace view sec.owner_gaps as
select c.relname::text as object_name, 'owned by app_business' as problem
from pg_class c
join pg_namespace n on n.oid = c.relnamespace
where n.nspname = 'public' and c.relkind in ('r', 'p', 'v', 'm') and pg_get_userbyid(c.relowner) = 'app_business'
union all
select rolname::text, 'app_business is superuser or BYPASSRLS'
from pg_roles
where rolname = 'app_business' and (rolsuper or rolbypassrls);

-- Everything in one place: the pipeline runs `select * from sec.security_gaps` and fails if it returns rows.
create or replace view sec.security_gaps as
select 'rls' as kind, table_name::text as object_name, 'tenant_id without enabled, forced RLS and policy' as detail
from sec.rls_gaps
union all
select 'definer_function', schema_name || '.' || function_name,
       case when owner_bypasses_rls then 'owner ' || owner || ' bypasses RLS' else 'no fixed search_path' end
from sec.definer_gaps
union all
select 'view', schema_name || '.' || view_name, 'owner ' || owner || ' bypasses RLS; use security_invoker = true'
from sec.view_gaps
union all
select 'materialized_view', schema_name || '.' || view_name, 'no RLS on materialized views'
from sec.matview_gaps
union all
select 'foreign_key', table_name || '.' || constraint_name, 'does not include tenant_id; references ' || references_table
from sec.fk_gaps
union all
select 'ownership', object_name, problem
from sec.owner_gaps;
