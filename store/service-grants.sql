-- The virus scanner (Edge Function scan-version) works as the service_role. Newer Supabase projects don't give that
-- role table access by default, so it couldn't read versions ("no such version"). Run once in the SQL Editor.
grant usage on schema public to service_role;
grant select, insert, update, delete on public.authors, public.apps, public.versions, public.admins to service_role;
grant select on public.catalog to service_role;
grant usage on all sequences in schema public to service_role;
grant execute on all functions in schema public to service_role;
