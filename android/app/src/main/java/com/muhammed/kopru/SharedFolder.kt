package com.muhammed.kopru

import android.content.Context
import android.net.Uri
import android.provider.DocumentsContract
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.FileNotFoundException
import java.io.IOException

// Bilgisayarın telefonda görebileceği tek klasör. Her bilgisayar için ayrı seçilir (bkz. Grants); kullanıcı seçmedikçe
// bilgisayar telefonun hiçbir dosyasını göremez. Seçilen klasörün dışına çıkılamaz: Android, izin verilen ağacın
// dışındaki kimlikleri reddeder. Kullanıcı ayrıca açarsa bilgisayar bu klasöre dosya da koyabilir; silemez,
// değiştiremez, üzerine yazamaz. İstekler bağlı bilgisayarın klasörüne ve iznine göre cevaplanır.
object SharedFolder {

    // Bilgisayarın isteğine yanıt: "files-list <kimlik>" klasörün içeriği, "files-get <kimlik>" dosyayı gönderir.
    fun answer(context: Context, command: String, id: String): String {
        val grants = Prefs(context).linkedGrants
        val tree = grants.folder?.let(Uri::parse)
            ?: return JSONObject().put("error", context.getString(R.string.folder_share_off)).toString()
        return try {
            when (command) {
                "files-list" -> list(context, tree, id, writable(context, grants)).toString()
                else -> fetch(context, tree, id).toString()
            }
        } catch (_: JSONException) {
            JSONObject().put("error", context.getString(R.string.data_failed)).toString()
        } catch (e: RuntimeException) {
            JSONObject().put("error", e.message ?: context.getString(R.string.data_failed)).toString()
        }
    }

    private fun list(context: Context, tree: Uri, id: String, writable: Boolean): JSONObject {
        val folder = id.ifEmpty { DocumentsContract.getTreeDocumentId(tree) }
        val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, folder)
        val items = mutableListOf<JSONObject>()
        context.contentResolver.query(
            children,
            arrayOf(
                DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                DocumentsContract.Document.COLUMN_MIME_TYPE,
                DocumentsContract.Document.COLUMN_SIZE,
                DocumentsContract.Document.COLUMN_LAST_MODIFIED,
            ),
            null, null, null,
        )?.use { cursor ->
            while (cursor.moveToNext()) {
                items += JSONObject()
                    .put("id", cursor.getString(0))
                    .put("name", cursor.getString(1).orEmpty())
                    .put("folder", cursor.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR)
                    .put("size", if (cursor.isNull(3)) 0 else cursor.getLong(3))
                    .put("modified", if (cursor.isNull(4)) 0 else cursor.getLong(4))
            }
        }
        val sorted = items.sortedWith(compareBy({ !it.getBoolean("folder") }, { it.getString("name").lowercase() }))
        return JSONObject().put("id", folder).put("items", JSONArray(sorted)).put("writable", writable)
    }

    // Dosya, telefondan bilgisayara gönderilen her dosya gibi bilgisayarın İndirilenler klasörüne gider.
    private fun fetch(context: Context, tree: Uri, id: String): JSONObject {
        val document = DocumentsContract.buildDocumentUriUsingTree(tree, id)
        FileTransferService.upload(context, arrayListOf(document))
        return JSONObject().put("ok", true).put("id", id)
    }

    // Eskiden klasör sadece okuma izniyle seçiliyordu: yazma için Android'in kalıcı yazma izni de durmalı.
    fun hasWriteGrant(context: Context, folder: String?): Boolean {
        val tree = folder?.let(Uri::parse) ?: return false
        return context.contentResolver.persistedUriPermissions.any { it.uri == tree && it.isWritePermission }
    }

    fun writable(context: Context, grants: Grants) = grants.folderWritable && hasWriteGrant(context, grants.folder)

    // Bağlı bilgisayar bu klasöre dosya koyabilir mi.
    fun writable(context: Context) = writable(context, Prefs(context).linkedGrants)

    // Bilgisayarın attığı dosya. "folderId" bilgisayarda açık olan klasör (boşsa paylaşılan klasörün kendisi),
    // "relativePath" sürüklenen klasörlerin içindekiler için alt klasörlü yol, örneğin "Tatil/1.jpg". Eksik alt
    // klasörler kurulur. Aynı adlı dosya varsa Android yenisine "(1)" ekler; var olan dosyaya dokunulmaz.
    fun create(context: Context, folderId: String, relativePath: String): PhoneFiles.SavedFile {
        val failed = context.getString(R.string.file_folder_failed)
        val grants = Prefs(context).linkedGrants
        if (!writable(context, grants)) throw IOException(context.getString(R.string.folder_share_write_off))
        val tree = grants.folder?.let(Uri::parse) ?: throw IOException(failed)
        val parts = relativePath.replace('\\', '/').split('/').map { it.trim() }
            .filter { it.isNotEmpty() && it != "." && it != ".." }
        if (parts.isEmpty() || parts.size > MAX_DEPTH) throw IOException(failed)

        val resolver = context.contentResolver
        try {
            var folder = folderId.ifEmpty { DocumentsContract.getTreeDocumentId(tree) }
            for (name in parts.dropLast(1)) folder = childFolder(context, tree, folder, name)
            val parent = DocumentsContract.buildDocumentUriUsingTree(tree, folder)
            val file = DocumentsContract.createDocument(resolver, parent, "application/octet-stream", parts.last())
                ?: throw IOException(failed)
            val output = resolver.openOutputStream(file) ?: throw IOException(failed)
            return PhoneFiles.SavedFile(output, file) { DocumentsContract.deleteDocument(resolver, file) }
        } catch (_: FileNotFoundException) {
            throw IOException(failed)
        } catch (_: RuntimeException) {
            // Klasör silinmiş, izin kalkmış ya da kimlik ağacın dışında.
            throw IOException(failed)
        }
    }

    // Aynı adlı alt klasör varsa o kullanılır, yoksa kurulur.
    private fun childFolder(context: Context, tree: Uri, parent: String, name: String): String {
        val resolver = context.contentResolver
        val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, parent)
        resolver.query(
            children,
            arrayOf(
                DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                DocumentsContract.Document.COLUMN_MIME_TYPE,
            ),
            null, null, null,
        )?.use { cursor ->
            while (cursor.moveToNext()) {
                if (cursor.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR && cursor.getString(1) == name) {
                    return cursor.getString(0)
                }
            }
        }
        val created = DocumentsContract.createDocument(
            resolver, DocumentsContract.buildDocumentUriUsingTree(tree, parent), DocumentsContract.Document.MIME_TYPE_DIR, name,
        ) ?: throw FileNotFoundException(name)
        return DocumentsContract.getDocumentId(created)
    }

    private const val MAX_DEPTH = 32

    // Kullanıcıya gösterilecek ad, örneğin "Download" ya da "DCIM/Camera".
    fun label(folder: String?): String? {
        val tree = folder ?: return null
        val id = DocumentsContract.getTreeDocumentId(Uri.parse(tree))
        return id.substringAfter(':').ifEmpty { id }
    }
}
