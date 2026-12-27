package tech.jensk.synclet.core.api

import java.util.concurrent.TimeUnit
import okhttp3.OkHttpClient

object SyncHttp {
    /**
     * Redirects are never followed: a redirected request would take its body or a download token to another address.
     * No route of the server redirects, and the sign-in asks for the address the server really has.
     */
    fun client(appVersion: String): OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(60, TimeUnit.SECONDS)
        .writeTimeout(120, TimeUnit.SECONDS)
        .followRedirects(false)
        .followSslRedirects(false)
        .addInterceptor { chain ->
            chain.proceed(chain.request().newBuilder().header("User-Agent", "Synclet-Android/$appVersion").build())
        }
        .build()

    /** SSE: pings every 25 s; 60 s without any byte = dead connection (SYNC_API §5a). */
    fun sseClient(base: OkHttpClient): OkHttpClient = base.newBuilder()
        .readTimeout(60, TimeUnit.SECONDS)
        .callTimeout(0, TimeUnit.SECONDS)
        .retryOnConnectionFailure(false)
        .build()
}
