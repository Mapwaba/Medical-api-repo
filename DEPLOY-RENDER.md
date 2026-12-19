# Deploying the LandaDoc API to Render (free-tier demo)

This setup is for demos. For production, use the VPS setup in [DEPLOY.md](DEPLOY.md).

| Piece | Where it runs |
|---|---|
| 9 backend services | Render free web services, built from `docker/Dockerfile.service` (defined in [render.yaml](render.yaml)) |
| Postgres (all 8 database-backed services share it) | Neon (neon.tech), AWS Frankfurt region |
| Redis | Render free Key Value |
| RabbitMQ | CloudAMQP free plan |
| Document file storage | Cloudflare R2, or any S3-compatible bucket |
| Patient / Doctor / Admin web apps | Vercel: three projects from [Appointment-repo](https://github.com/Mapwaba/Appointment-repo). See its `DEPLOY-VERCEL.md`. |

## Free-tier limits

- **Services sleep after 15 minutes idle.** The first request after that takes 30–60 seconds. A sleeping service doesn't consume RabbitMQ messages, run the booking-expiry sweep or run Hangfire jobs. Messages wait in CloudAMQP until the service wakes.
- **Neon's free database sleeps after a few idle minutes.** The first query after that is a little slower; storage is small (about 0.5 GB). Check Neon's pricing page for the current limits.
- **Free instance hours are shared.** A workspace gets 750 per month across all services. Sleeping services don't use any.

## 1. Accounts outside Render

1. **Neon:** create a project named `landadoc` in region **AWS Europe Central 1 (Frankfurt)**. Under **Connect**, copy the **pooled** address (its host contains `-pooler`) and remove `&channel_binding=require` from the end: Npgsql doesn't accept that option. Keep `?sslmode=require`. To move existing data from another Postgres: `docker run --rm -it postgres:17 sh -c "pg_dump --no-owner --no-acl -Fc 'OLD_URL' | pg_restore --no-owner --no-acl -d 'NEON_DIRECT_URL'"`, using Neon's **direct** (not pooled) address.
1. **CloudAMQP:** create a free instance, choosing the AWS `eu-central-1` region (close to Render's Frankfurt). From its details page, note the **host**, **user**, **password** and **vhost**. On CloudAMQP the vhost usually has the same value as the user.
2. **Cloudflare R2:**
   1. Create a bucket named `landadoc-documents`.
   2. Create an R2 API token with Object Read & Write permission on that bucket. Note the **Access Key ID** and **Secret Access Key**.
   3. Note the S3 endpoint: `https://<account-id>.r2.cloudflarestorage.com`.

## 2. Backend on Render

1. Render → **New → Blueprint** → connect `Mapwaba/Medical-api-repo`. The Render GitHub app has to be installed on the **Mapwaba** account, so the repo owner may need to approve it.
2. Render reads `render.yaml` and asks for every `sync: false` value:
   - `S3__ServiceUrl`, `S3__AccessKey`, `S3__SecretKey`: the R2 values from step 1.
   - `Frontend__PatientBaseUrl`: `https://landadoc-patient.vercel.app`, or whatever URL the Patient app gets on Vercel. You can change it later.
   - `Admin__Email`, `Admin__Password` (Identity): the first admin account, created at startup. Use a real email and a password of at least 8 characters; sign in with them on the Admin website.
   - Stripe, Makuta, Twilio, SendGrid: test keys, or leave them blank for now.
   - `MokoAfrika__BaseUrl`: `https://sandbox.gofreshpay.com/api/v1/gateway` to test mobile money with Moko Afrika's sandbox (sign up on sandbox.gofreshpay.com for the merchant ID and secret; the sandbox AES and HMAC keys are on its callbacks page). Use `https://api.gofreshpay.com/api/v1/gateway`, or leave it blank, for real payments.
3. Click **Apply**. The first deploy of each service fails because RabbitMQ isn't configured yet. That's expected.
4. Go to **Env Groups → landadoc-shared** and add:

   | Key | Value |
   |---|---|
   | `RabbitMq__Host` | CloudAMQP host, e.g. `rat.rmq2.cloudamqp.com` |
   | `RabbitMq__VirtualHost` | CloudAMQP vhost |
   | `RabbitMq__Username` | CloudAMQP user |
   | `RabbitMq__Password` | CloudAMQP password |
   | `Cors__AllowedOrigins__0` | `https://landadoc-patient.vercel.app` |
   | `Cors__AllowedOrigins__1` | `https://landadoc-doctor.vercel.app` |
   | `Cors__AllowedOrigins__2` | `https://landadoc-admin.vercel.app` |
   | `ConnectionStrings__Conx` | Neon pooled address from step 1 |

   Blueprint syncs keep keys you add in the dashboard, so you only do this once.
5. Redeploy every service: open each one → **Manual Deploy → Deploy latest commit**. Each service creates its own tables on first boot (`Database__MigrateOnStartup=true`).
6. Check `https://landadoc-identity.onrender.com/health` and the other services' `/health` endpoints. Each should return `{"status":"healthy"}`.
7. Optional: send all services' logs to one place and get alerts when a service is down. See [MONITORING.md](MONITORING.md).

**If Render added a suffix to a name** (for example `landadoc-identity-x7k2.onrender.com`, because the plain name was taken):
- Update that URL in `deploy/vercel/appsettings.Production.json` in Appointment-repo.
- If the service is Appointment, update `Services__AppointmentBaseUrl` on the Review service.
- If the service is Payment, update `MokoAfrika__CallbackBaseUrl` on the Payment service.

## 3. Frontends

Deploy the three web apps from Appointment-repo by following its `DEPLOY-VERCEL.md`.

If a frontend ends up with a different URL than the table in step 2.4 assumes, update the matching `Cors__AllowedOrigins__*` value in the env group. If it is the Patient app, also update `Frontend__PatientBaseUrl` on Payment.

## 4. Webhooks (only if you're testing payments)

- Stripe → webhook endpoint `https://landadoc-payment.onrender.com/api/payments/webhook/stripe`.
- MokoAfrika sends its callback to `MokoAfrika__CallbackBaseUrl` + `/api/payments/webhook/moko`. That's already set in `render.yaml`.

## Redeploying

Pushing to `main` redeploys automatically: Render rebuilds all 9 services.
