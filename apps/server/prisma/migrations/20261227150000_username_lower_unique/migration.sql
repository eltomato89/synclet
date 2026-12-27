-- Usernames are unique regardless of case: they are folder names (one folder on case-insensitive file
-- systems) and logins are looked up case-insensitively. Prisma cannot describe an expression index.
-- An installation that already has such a pair must not fail to start: it keeps working without the
-- index; rename or delete one of the users and create the index by hand.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM "User" GROUP BY LOWER("username") HAVING COUNT(*) > 1) THEN
    RAISE WARNING 'users whose names differ in case only exist: index User_username_lower_key was not created';
  ELSE
    CREATE UNIQUE INDEX "User_username_lower_key" ON "User" (LOWER("username"));
  END IF;
END $$;
