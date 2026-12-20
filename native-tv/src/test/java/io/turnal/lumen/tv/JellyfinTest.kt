package io.turnal.lumen.tv

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.Assert.*
import org.junit.Test

class JellyfinTest {
    @Test fun serverAddressesPreserveProxyPathsAndRestrictCleartextToLan() {
        assertEquals("https://tv.example/living", baseAddress("TV.example/living/web/index.html"))
        assertEquals("http://10.0.2.2:18096", baseAddress("http://10.0.2.2:18096/"))
        assertThrows(IllegalArgumentException::class.java) { baseAddress("http://tv.example") }
    }

    @Test fun quickConnectUsesTheProxyPathAndNewSessionForHome() {
        MockWebServer().use { server ->
            val base = server.url("/jellyfin").toString()
            server.enqueue(MockResponse().setBody("""{"Secret":"challenge+value","Code":"123456"}"""))
            server.enqueue(MockResponse().setBody("""{"Authenticated":true}"""))
            server.enqueue(MockResponse().setBody("""{"AccessToken":"test-session"}"""))
            server.enqueue(MockResponse().setBody("""{"Rows":[]}"""))
            runBlocking {
                val token = Jellyfin(base, "device").signIn { assertEquals("123456", it) }
                Jellyfin(base, "device", token).home()
            }
            val first = server.takeRequest()
            assertEquals("POST", first.method)
            assertEquals("/jellyfin/QuickConnect/Initiate", first.path)
            assertFalse(first.getHeader("Authorization")!!.contains("Token="))
            assertEquals("/jellyfin/QuickConnect/Connect?secret=challenge%2Bvalue", server.takeRequest().path)
            val login = server.takeRequest()
            assertEquals("/jellyfin/Users/AuthenticateWithQuickConnect", login.path)
            assertEquals("""{"Secret":"challenge+value"}""", login.body.readUtf8())
            val home = server.takeRequest()
            assertEquals("/jellyfin/Lumen/Home", home.path)
            assertTrue(home.getHeader("Authorization")!!.contains("Token=\"test-session\""))
        }
    }

    @Test fun reportServerErrorsAndDoNotFollowRedirects() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "device", "test-session")
            server.enqueue(MockResponse().setResponseCode(302).setHeader("Location", server.url("/another-path")))
            server.enqueue(MockResponse().setResponseCode(401))
            for (status in listOf(302, 401)) {
                val failure = assertThrows(ServerError::class.java) { runBlocking { client.home() } }
                assertEquals(status, failure.status)
            }
            assertEquals(2, server.requestCount)
        }
    }
}
