# Deploying LandaDoc to Railway + Vercel

| Piece | Where it runs |
|---|---|
| 9 backend services | Railway, one service each, all built from `docker/Dockerfile.service` (settings in [railway.json](railway.json)) |
| Postgres (shared by the 8 services that have a database) | Railway Postgres, in the same Railway project |
| Redis (Availability and Search) | Railway Redis, in the same Railway project |
| RabbitMQ | CloudAMQP free plan |
| Document file storage | Cloudflare R2, or any S3-compatible bucket |
| Patient / Doctor / Admin web apps | 3 Vercel projects, built by [deploy/vercel/build.sh](https://github.com/Mapwaba/Appointment-repo/blob/main/deploy/vercel/build.sh) |

Each service has a public address of its own, given by Railway (until LandaDoc has its own domain, see section 4):

| Service | Address |
|---|---|
| Identity | `https://landadoc-identity.up.railway.app` |
| Appointment | `https://landadoc-appointment.up.railway.app` |
| Availability | `https://landadoc-availability.up.railway.app` |
| Payment | `https://landadoc-payment.up.railway.app` |
| Notification | `https://landadoc-notification.up.railway.app` |
| Admin | `https://landadoc-admin.up.railway.app` |
| Search | `https://landadoc-search.up.railway.app` |
| Document | `https://landadoc-document.up.railway.app` |
| Review | `https://landadoc-review.up.railway.app` |

The web apps ([deploy/vercel/appsettings.Production.json](https://github.com/Mapwaba/Appointment-repo/blob/main/deploy/vercel/appsettings.Production.json)) and the mobile apps ([config.dart](https://github.com/Mapwaba/landadoc-repo/blob/main/src/Mobile/landadoc_common/lib/src/config.dart)) use these addresses. They only work if each service has exactly the name shown in section 3.

## Cost

Railway charges for the memory and CPU each service actually uses, about $10 per GB of memory and $20 per vCPU each month. The Hobby plan's $5 fee counts toward that use. Postgres is billed the same way, plus the disk its data uses. Expect roughly $30–50 a month for the 9 services, Postgres and Redis at low traffic. CloudAMQP, R2 and Vercel stay free at LandaDoc's current size. Check each provider's pricing page for current figures.

## 1. Accounts outside Railway and Vercel

1. **CloudAMQP:** a free instance in AWS `eu-central-1`. From its details page, note the **host**, **user**, **password** and **vhost**. On CloudAMQP the vhost usually has the same value as the user.
2. **Cloudflare R2:**
   1. Create a bucket named `landadoc-documents`.
   2. Create an R2 API token with Object Read & Write permission on that bucket. Note the **Access Key ID** and **Secret Access Key**.
   3. Note the S3 endpoint: `https://<account-id>.r2.cloudflarestorage.com`.
3. **A JWT secret:** a long random value that all 9 services share. In PowerShell:

   ```powershell
   [Convert]::ToBase64String((1..48 | ForEach-Object { Get-Random -Maximum 256 }) -as [byte[]])
   ```

## 2. Railway project

1. Sign up at [railway.com](https://railway.com) and choose the **Hobby** plan.
2. In **Account Settings → Integrations**, connect GitHub. Give the Railway app access to `Mapwaba/Medical-api-repo`. The Mapwaba account owner may need to approve it.
3. Click **New Project → Empty Project** and name it `landadoc`.
4. Add the shared values once. Open **Project Settings → Shared Variables** and add:

   | Key | Value |
   |---|---|
   | `Jwt__Secret` | the value from step 1.3 |
   | `RabbitMq__Host` | CloudAMQP host, e.g. `rat.rmq2.cloudamqp.com` |
   | `RabbitMq__VirtualHost` | CloudAMQP vhost |
   | `RabbitMq__Username` | CloudAMQP user |
   | `RabbitMq__Password` | CloudAMQP password |

5. Add Postgres: in the project, click **Create → Database → PostgreSQL**. Keep the name `Postgres`, and set its **Region** to **EU West (Amsterdam)**, like the services. The services reach it on Railway's private network through `${{Postgres.DATABASE_URL}}` (see the common block in section 3), and create their tables themselves on first start.
6. Add Redis: in the project, click **Create → Database → Redis**. Keep the name `Redis`.

## 3. The 9 services

Repeat these steps for each service in the table below.

1. In the project, click **Create → GitHub Repo → `Mapwaba/Medical-api-repo`**.
2. Open the new service. Under **Settings**:
   - **Service name:** the name from the table, e.g. `landadoc-identity`.
   - **Region** (under Deploy): **EU West (Amsterdam)**, the same region as Postgres and Redis.
   - Leave **Root Directory** empty. Railway reads [railway.json](railway.json), which builds `docker/Dockerfile.service` and checks `/health` before switching to a new version.
3. Open **Variables → Raw Editor**. Paste the common block below, then add the service's own lines from its section further down. Click **Update Variables**.
4. Railway builds and deploys. The first build takes a few minutes.

| Service name | `PROJECT_PATH` | `ASSEMBLY_NAME` |
|---|---|---|
| `landadoc-identity` | `src/Services/Identity/LandaDoc.Identity.csproj` | `LandaDoc.Identity` |
| `landadoc-appointment` | `src/Services/Appointment/LandaDoc.Appointment.csproj` | `LandaDoc.Appointment` |
| `landadoc-availability` | `src/Services/Availability/LandaDoc.Availability.csproj` | `LandaDoc.Availability` |
| `landadoc-payment` | `src/Services/Payment/LandaDoc.Payment.csproj` | `LandaDoc.Payment` |
| `landadoc-notification` | `src/Services/Notification/LandaDoc.Notification.csproj` | `LandaDoc.Notification` |
| `landadoc-admin` | `src/Services/Admin/LandaDoc.Admin.csproj` | `LandaDoc.Admin` |
| `landadoc-search` | `src/Services/Search/LandaDoc.Search.csproj` | `LandaDoc.Search` |
| `landadoc-document` | `src/Services/Document/LandaDoc.Document.csproj` | `LandaDoc.Document` |
| `landadoc-review` | `src/Services/Review/LandaDoc.Review.csproj` | `LandaDoc.Review` |

Railway passes a service's variables to `docker build`, which is how `PROJECT_PATH` and `ASSEMBLY_NAME` reach the Dockerfile.

**Common block (every service).** Replace the two `PROJECT_PATH` / `ASSEMBLY_NAME` values with the service's own:

```
PROJECT_PATH="src/Services/Identity/LandaDoc.Identity.csproj"
ASSEMBLY_NAME="LandaDoc.Identity"
ASPNETCORE_ENVIRONMENT="Production"
PORT="8080"
Database__MigrateOnStartup="true"
Jwt__Issuer="landadoc"
Jwt__Secret="${{shared.Jwt__Secret}}"
ConnectionStrings__Conx="${{Postgres.DATABASE_URL}}"
RabbitMq__Host="${{shared.RabbitMq__Host}}"
RabbitMq__VirtualHost="${{shared.RabbitMq__VirtualHost}}"
RabbitMq__Username="${{shared.RabbitMq__Username}}"
RabbitMq__Password="${{shared.RabbitMq__Password}}"
RabbitMq__Port="5671"
RabbitMq__UseSsl="true"
Cors__AllowedOrigins__0="https://landadoc-patient.vercel.app"
Cors__AllowedOrigins__1="https://landadoc-doctor.vercel.app"
Cors__AllowedOrigins__2="https://landadoc-admin.vercel.app"
```

The `landadoc.fr` website addresses are built into the code ([FrontendOrigins.cs](src/LandaDoc.Shared/Security/FrontendOrigins.cs)). The three `Cors__` lines only add the `vercel.app` addresses.

`${{Postgres.DATABASE_URL}}` is the database's private address (`postgresql://…@postgres.railway.internal:5432/railway`); the services convert that form themselves. It only works if the database service is named exactly `Postgres`. Don't use `DATABASE_PUBLIC_URL`: it goes out over the internet and is billed as outgoing traffic.

Calls between services use Railway's private network (`*.railway.internal`), which is faster than the public internet and doesn't count as outgoing traffic. The `${{landadoc-appointment.RAILWAY_PRIVATE_DOMAIN}}` lines below only work if the Appointment service is named exactly `landadoc-appointment`.

**Identity** also needs:

```
Admin__Email="the first admin's email"
Admin__Password="at least 8 characters"
Services__AppointmentBaseUrl="http://${{landadoc-appointment.RAILWAY_PRIVATE_DOMAIN}}:8080"
```

The first admin is created (or promoted) at startup; the web apps can't create admins. Sign in with this account on the Admin website. Changing the password here later resets that admin's password.

**Availability** and **Search** also need:

```
ConnectionStrings__Redis="${{Redis.RAILWAY_PRIVATE_DOMAIN}}:6379,password=${{Redis.REDIS_PASSWORD}}"
```

Use this form, not `${{Redis.REDIS_URL}}`: with the `redis://` address, Redis refused the password (`WRONGPASS invalid username-password pair` in the service's logs, and every search or free-times request failed with error 500 while `/health` still said healthy). If the Redis service's variable is called `REDISPASSWORD`, use that name.

**Review** also needs:

```
Services__AppointmentBaseUrl="http://${{landadoc-appointment.RAILWAY_PRIVATE_DOMAIN}}:8080"
```

**Document** also needs:

```
Services__AppointmentBaseUrl="http://${{landadoc-appointment.RAILWAY_PRIVATE_DOMAIN}}:8080"
S3__ServiceUrl="https://<account-id>.r2.cloudflarestorage.com"
S3__AccessKey="R2 access key id"
S3__SecretKey="R2 secret access key"
S3__BucketName="landadoc-documents"
```

**Payment** also needs:

```
Services__AppointmentBaseUrl="http://${{landadoc-appointment.RAILWAY_PRIVATE_DOMAIN}}:8080"
Frontend__PatientBaseUrl="https://landadoc-patient.vercel.app"
Makuta__Environment="dev"
Makuta__FeeMode="ADD"
Makuta__ClientId=""
Makuta__ClientSecret=""
Makuta__Extension=""
Makuta__PrivateKey=""
Stripe__SecretKey=""
Stripe__WebhookSecret=""
```

- `Makuta__Environment`: `dev` is Makuta's test environment (dev-pg.makuta.cash); `prod` takes real money (pg.makuta.cash).
- `Makuta__FeeMode`: `ADD` means the patient pays the price plus Makuta's fee, and the doctor receives the full price.
- Makuta credentials: ask support@makuta.cash for access. Makuta sends the `client_id`, `client_secret` and X-Extension. Make an RSA key pair (`openssl genrsa -out makuta.key 2048`, then `openssl rsa -in makuta.key -pubout -out makuta.pub`), send Makuta `makuta.pub`, and paste the contents of `makuta.key` into `Makuta__PrivateKey`.
- Leave the Stripe and Makuta values empty until you have them. Payments then report that they aren't set up, and everything else works.

**Notification** also needs (leave empty until you have the accounts; until then, emails and SMS, including password-reset codes, aren't sent):

```
Twilio__AccountSid=""
Twilio__AuthToken=""
Twilio__From=""
SendGrid__ApiKey=""
SendGrid__From=""
```

### Order and first start

Create Appointment before Identity, Review, Document and Payment, so that their `${{landadoc-appointment...}}` references resolve. If one of them was created first, redeploy it after Appointment exists (service → **Deployments → ⋮ → Redeploy**).

Each service creates its own tables in Postgres on first start (`Database__MigrateOnStartup=true`).

## 4. Public addresses

For each service:

1. In Railway, open the service → **Settings → Networking → Generate Domain**, with port **8080**.
2. Click the pencil next to the address Railway gives and change it to the one in the table at the top, e.g. `landadoc-identity.up.railway.app`. The web and mobile apps expect exactly these names.

Then check that `https://landadoc-identity.up.railway.app/health` and the other eight `/health` addresses each return `{"status":"healthy"}`.

### Later: LandaDoc's own domain

Once LandaDoc has a domain, give each service an address such as `identity.api.<domain>` (service → **Settings → Networking → Custom Domain**, port 8080) and create the CNAME and TXT records Railway shows at the domain's registrar. Then switch [deploy/vercel/appsettings.Production.json](https://github.com/Mapwaba/Appointment-repo/blob/main/deploy/vercel/appsettings.Production.json) and the mobile apps' [config.dart](https://github.com/Mapwaba/landadoc-repo/blob/main/src/Mobile/landadoc_common/lib/src/config.dart) to the new addresses, build new APKs, and send Makuta and Stripe the new Payment address (section 6). After that, a change of host only means repointing the DNS records.

## 5. Frontends on Vercel

The three Vercel projects (`landadoc-patient`, `landadoc-doctor`, `landadoc-admin`) stay as they are. Each build points the app at the addresses in [deploy/vercel/appsettings.Production.json](https://github.com/Mapwaba/Appointment-repo/blob/main/deploy/vercel/appsettings.Production.json), so a push to the web repo is enough.

To create them from scratch: **Add New → Project → import `Mapwaba/Appointment-repo`**, once per app:

| Project name | Root Directory |
|---|---|
| `landadoc-patient` | `src/Frontend/Patient` |
| `landadoc-doctor` | `src/Frontend/Doctor` |
| `landadoc-admin` | `src/Frontend/Admin` |

- Set Framework Preset to **Other** and leave the build settings alone. Each folder's `vercel.json` supplies them.
- Keep **"Include files outside the root directory"** enabled (it's the default).
- The apps are used at their `vercel.app` addresses (`https://landadoc-patient.vercel.app` and so on). [CUSTOM-DOMAIN.md](https://github.com/Mapwaba/Appointment-repo/blob/main/CUSTOM-DOMAIN.md) describes how a domain of LandaDoc's own was connected to them before.

## 6. Webhooks

- Stripe → webhook endpoint `https://landadoc-payment.up.railway.app/api/payments/webhook/stripe`.
- Makuta → callback URL `https://landadoc-payment.up.railway.app/api/payments/webhook/makuta`. Makuta registers this URL at onboarding, not per request, so send it to Makuta.

## 7. Mobile apps

The Android apps call the `landadoc-*.up.railway.app` addresses, and open the websites at their `vercel.app` addresses. Apps built before the move call the old `onrender.com` addresses and stop working once those services are gone, so give users the new APKs.

## Redeploying

Pushing to `main` on `Mapwaba/Medical-api-repo` rebuilds all 9 services on Railway. Pushing to `Mapwaba/Appointment-repo` rebuilds the 3 web apps on Vercel.

To redeploy one service without a code change: service → **Deployments → ⋮ → Redeploy**.

## Logs and alerts

Each Railway service shows its logs under **Deployments → View logs**, or **Observability** for the whole project. For logs from all services in one place and down alerts, see [MONITORING.md](MONITORING.md).
