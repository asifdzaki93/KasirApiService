export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (request.method === "GET" && url.pathname === "/health") {
      return json({ ok: true, service: "simpos-tunnel-provisioner" });
    }
    if (request.method !== "POST" || url.pathname !== "/register") {
      return json({ error: "Not found" }, 404);
    }

    const expectedKey = env.PROVISION_KEY || "";
    const providedKey = request.headers.get("X-Provision-Key") || "";
    if (!expectedKey || providedKey !== expectedKey) {
      return json({ error: "Unauthorized: invalid X-Provision-Key" }, 401);
    }

    let body;
    try {
      body = await request.json();
    } catch {
      return json({ error: "Invalid JSON body" }, 400);
    }

    const storeName = String(body.storeName || "toko").trim();
    const machineId = String(body.machineId || "").trim().toLowerCase().replace(/[^a-z0-9]/g, "");
    const port = Math.min(65535, Math.max(1, Number(body.port || 5050)));
    if (machineId.length < 4) {
      return json({ error: "machineId wajib diisi (minimal 4 karakter)" }, 400);
    }

    const shortId = machineId.slice(0, 8);
    const slug = slugify(storeName);
    const baseDomain = env.BASE_DOMAIN || "sarungtambalan.my.id";
    const accountId = env.CF_ACCOUNT_ID;
    const zoneId = env.CF_ZONE_ID;
    const apiToken = env.CF_API_TOKEN;

    if (!accountId || !zoneId || !apiToken) {
      return json({ error: "Worker secret CF_ACCOUNT_ID / CF_ZONE_ID / CF_API_TOKEN belum lengkap" }, 500);
    }

    const cfHeaders = {
      Authorization: `Bearer ${apiToken}`,
      "Content-Type": "application/json"
    };

    try {
      // 1. Cek apakah mesin ini sudah punya tunnel sebelumnya (idempotent)
      const listRes = await cfFetch(
        `https://api.cloudflare.com/client/v4/accounts/${accountId}/cfd_tunnel?is_deleted=false&per_page=100`,
        { headers: cfHeaders }
      );
      const tunnels = listRes.result || [];
      const existing = tunnels.find(t => typeof t.name === "string" && t.name.endsWith(`-${shortId}`));

      if (existing) {
        const cfgRes = await cfFetch(
          `https://api.cloudflare.com/client/v4/accounts/${accountId}/cfd_tunnel/${existing.id}/configurations`,
          { headers: cfHeaders }
        );
        const hostname = cfgRes?.result?.config?.ingress?.[0]?.hostname || `${slug}.${baseDomain}`;
        const tokRes = await cfFetch(
          `https://api.cloudflare.com/client/v4/accounts/${accountId}/cfd_tunnel/${existing.id}/token`,
          { headers: cfHeaders }
        );
        return json({
          hostname,
          publicUrl: `https://${hostname}`,
          tunnelToken: tokRes.result,
          tunnelId: existing.id,
          existing: true
        });
      }

      // 2. Cari subdomain unik berurutan: mariz, mariz-2, mariz-3, ...
      const dnsRes = await cfFetch(
        `https://api.cloudflare.com/client/v4/zones/${zoneId}/dns_records?type=CNAME&per_page=100`,
        { headers: cfHeaders }
      );
      const usedHostnames = new Set((dnsRes.result || []).map(r => String(r.name || "").toLowerCase()));

      let hostname = `${slug}.${baseDomain}`;
      let seq = 2;
      while (usedHostnames.has(hostname.toLowerCase())) {
        hostname = `${slug}-${seq}.${baseDomain}`;
        seq++;
      }

      // 3. Buat Remote-Managed Tunnel baru
      const tunnelName = `simpos-${slug}-${shortId}`;
      const createRes = await cfFetch(
        `https://api.cloudflare.com/client/v4/accounts/${accountId}/cfd_tunnel`,
        {
          method: "POST",
          headers: cfHeaders,
          body: JSON.stringify({ name: tunnelName, config_src: "cloudflare" })
        }
      );
      const tunnelId = createRes.result.id;

      // 4. Konfigurasi Ingress: hostname -> http://127.0.0.1:{port}
      await cfFetch(
        `https://api.cloudflare.com/client/v4/accounts/${accountId}/cfd_tunnel/${tunnelId}/configurations`,
        {
          method: "PUT",
          headers: cfHeaders,
          body: JSON.stringify({
            config: {
              ingress: [
                { hostname, service: `http://127.0.0.1:${port}` },
                { service: "http_status:404" }
              ]
            }
          })
        }
      );

      // 5. Buat DNS CNAME proxied
      await cfFetch(
        `https://api.cloudflare.com/client/v4/zones/${zoneId}/dns_records`,
        {
          method: "POST",
          headers: cfHeaders,
          body: JSON.stringify({
            type: "CNAME",
            name: hostname,
            content: `${tunnelId}.cfargotunnel.com`,
            proxied: true,
            comment: `SIMPOS Auto-Tunnel: ${storeName} (${shortId})`
          })
        }
      );

      // 6. Ambil tunnel token khusus toko ini
      const tokRes = await cfFetch(
        `https://api.cloudflare.com/client/v4/accounts/${accountId}/cfd_tunnel/${tunnelId}/token`,
        { headers: cfHeaders }
      );

      return json({
        hostname,
        publicUrl: `https://${hostname}`,
        tunnelToken: tokRes.result,
        tunnelId,
        existing: false
      });
    } catch (err) {
      return json({ error: String(err?.message || err) }, 502);
    }
  }
};

function slugify(input) {
  const s = input
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 32);
  return s || "toko";
}

async function cfFetch(url, options) {
  const res = await fetch(url, options);
  const data = await res.json();
  if (!res.ok || data.success === false) {
    const msg = data?.errors?.map(e => e.message).join("; ") || `HTTP ${res.status}`;
    throw new Error(`Cloudflare API error: ${msg}`);
  }
  return data;
}

function json(payload, status = 200) {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { "Content-Type": "application/json" }
  });
}

