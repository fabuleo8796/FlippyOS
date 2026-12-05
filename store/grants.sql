grant select on public.catalog to anon, authenticated;

-- Newer Supabase projects don't grant table access to the API roles by default. RLS above still decides
-- which rows each role may see or change; these grants only open the doors that the policies guard.
grant usage on schema public to anon, authenticated;
grant select on public.authors, public.apps, public.versions to anon, authenticated;
grant insert, update on public.authors to authenticated;
grant insert, update, delete on public.apps, public.versions to authenticated;
grant select on public.admins to authenticated;
grant usage on all sequences in schema public to authenticated;
grant execute on function public.is_admin(), public.owns_app(text), public.app_is_live(text) to anon, authenticated;
-- The virus scanner (Edge Function scan-version) works as the service_role. Newer Supabase projects don't give that
-- role table access by default, so it couldn't read versions ("no such version"). Run once in the SQL Editor.
grant usage on schema public to service_role;
grant select, insert, update, delete on public.authors, public.apps, public.versions, public.admins to service_role;
grant select on public.catalog to service_role;
grant usage on all sequences in schema public to service_role;
grant execute on all functions in schema public to service_role;
