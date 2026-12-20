package io.turnal.lumen.tv

import android.content.ContentProvider
import android.content.ContentValues
import android.content.Context
import android.database.Cursor
import android.net.Uri
import android.os.ParcelFileDescriptor
import java.io.File
import java.io.FileNotFoundException

/**
 * Only Android's installer gets a temporary read grant for this one private file. The WebView app's provider uses a
 * fixed authority, so this one is keyed to the application ID and both apps can stay installed.
 */
class NativeUpdateProvider : ContentProvider() {
    companion object {
        const val TYPE = "application/vnd.android.package-archive"
        fun uri(context: Context): Uri = Uri.parse("content://${context.packageName}.updates/${NativeRelease.APK}")
        fun apk(context: Context) = File(context.filesDir, NativeRelease.APK)
    }

    override fun onCreate() = true
    override fun getType(uri: Uri) = if (uri == uri(context!!)) TYPE else null
    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        val context = context!!
        if (uri != uri(context) || mode != "r") throw FileNotFoundException()
        return ParcelFileDescriptor.open(apk(context), ParcelFileDescriptor.MODE_READ_ONLY)
    }

    override fun query(uri: Uri, columns: Array<String>?, where: String?, args: Array<String>?, order: String?): Cursor? = null
    override fun insert(uri: Uri, values: ContentValues?): Uri = throw UnsupportedOperationException()
    override fun update(uri: Uri, values: ContentValues?, where: String?, args: Array<String>?): Int =
        throw UnsupportedOperationException()
    override fun delete(uri: Uri, where: String?, args: Array<String>?): Int = throw UnsupportedOperationException()
}
