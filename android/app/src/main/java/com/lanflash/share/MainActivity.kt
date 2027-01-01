package com.lanflash.share

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.Outline
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.provider.OpenableColumns
import android.util.LruCache
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.view.ViewOutlineProvider
import android.view.inputmethod.EditorInfo
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.text.SimpleDateFormat
import java.util.ArrayDeque
import java.util.Date
import java.util.Locale

class MainActivity : AppCompatActivity() {

    private lateinit var tvShareStatus: TextView
    private lateinit var tvRemoteStatus: TextView
    private lateinit var tvShareEmpty: TextView
    private lateinit var tvRemoteEmpty: TextView
    private lateinit var tvSpeed: TextView
    private lateinit var tvProgressPct: TextView
    private lateinit var progressBar: ProgressBar
    private lateinit var btnCancelDownload: Button
    private lateinit var rvShared: RecyclerView
    private lateinit var rvRemote: RecyclerView

    private lateinit var btnTabFiles: Button
    private lateinit var btnTabChat: Button
    private lateinit var layoutFiles: View
    private lateinit var layoutChat: View
    private lateinit var tvOnlinePeers: TextView
    private lateinit var tvChatStatus: TextView
    private lateinit var tvChatEmpty: TextView
    private lateinit var etNickname: EditText
    private lateinit var etChatInput: EditText
    private lateinit var btnSendChat: Button
    private lateinit var rvChat: RecyclerView

    private val thumbCache: LruCache<String, Bitmap> by lazy {
        val maxKb = (Runtime.getRuntime().maxMemory() / 1024L).toInt()
        val cacheKb = maxOf(4096, maxKb / 12)
        object : LruCache<String, Bitmap>(cacheKb) {
            override fun sizeOf(key: String, value: Bitmap): Int = maxOf(1, value.byteCount / 1024)
        }
    }
    private val inFlightThumbs = HashSet<String>()
    private val downloadedResults = HashMap<String, MultiDownloader.DownloadedFileResult>()
    private val downloadQueue = ArrayDeque<RemoteFileItem>()
    private val queuedKeys = HashSet<String>()
    private var queueTotalCount = 0
    private var queueCompletedCount = 0

    private val sharedAdapter = SharedAdapter { fid ->
        shareService?.removeSharedFile(fid)
        refreshSharedList()
    }
    private val remoteAdapter = RemoteAdapter(
        onPreview = { item -> showImagePreviewDialog(item) },
        onPrimaryAction = { item ->
            val done = downloadedResults[item.uniqueKey]
            if (done != null && !queuedKeys.contains(item.uniqueKey)) {
                openDownloadedFile(done)
            } else {
                enqueueDownloads(listOf(item))
            }
        },
        onRedownload = { item -> enqueueDownloads(listOf(item), forceRedownload = true) },
        getDownloaded = { key -> downloadedResults[key] },
        isQueued = { key -> queuedKeys.contains(key) },
        getThumb = { key -> thumbCache.get(key) },
        requestThumb = { item -> loadThumbnailIfNeeded(item) }
    )
    private val chatAdapter = ChatAdapter { text ->
        copyChatText(text)
    }

    private var shareService: ShareService? = null
    private var bound = false
    private val uiScope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var downloadJob: Job? = null
    private var currentRemoteItems: List<RemoteFileItem> = emptyList()
    private var customTreeUri: Uri? = null
    private val pendingSharedUris = ArrayList<Uri>()
    private var pendingSharedText: String? = null

    private val pickPhotosLauncher = registerForActivityResult(
        ActivityResultContracts.PickMultipleVisualMedia()
    ) { uris ->
        handlePickedUris(uris)
    }

    private val pickFilesLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        handlePickedUris(uris)
    }

    private fun handlePickedUris(uris: List<Uri>) {
        if (uris.isEmpty()) return
        for (u in uris) {
            try {
                contentResolver.takePersistableUriPermission(
                    u,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION
                )
            } catch (_: Throwable) {
            }
        }
        val svc = shareService
        if (svc != null) {
            svc.addSharedUris(uris)
            refreshSharedList()
            Toast.makeText(this, "已添加 ${uris.size} 个项目到广播队列", Toast.LENGTH_SHORT).show()
        } else {
            pendingSharedUris.addAll(uris)
        }
    }

    private val pickDownloadDirLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocumentTree()
    ) { uri ->
        if (uri != null) {
            try {
                contentResolver.takePersistableUriPermission(
                    uri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
                )
            } catch (_: Throwable) {
            }
            customTreeUri = uri
            getSharedPreferences("lan_share_prefs", Context.MODE_PRIVATE)
                .edit()
                .putString("custom_download_tree_uri", uri.toString())
                .apply()
            updateDownloadDirStatus()
            Toast.makeText(this, "已更新自定义下载目录", Toast.LENGTH_SHORT).show()
        }
    }

    private val requestPermLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ -> }

    private val serviceConn = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, service: IBinder?) {
            val binder = service as ShareService.LocalBinder
            val svc = binder.getService()
            shareService = svc
            bound = true
            val nid = svc.discovery.nodeId
            chatAdapter.selfNodeId = nid
            if (etNickname.text.isNullOrBlank()) {
                etNickname.setText("匿名-" + if (nid.length >= 4) nid.substring(0, 4) else nid)
            }
            svc.setRemoteListener { items ->
                runOnUiThread {
                    currentRemoteItems = items
                    remoteAdapter.submit(items)
                    tvRemoteEmpty.visibility = if (items.isEmpty()) View.VISIBLE else View.GONE
                    val total = items.sumOf { it.size }
                    tvRemoteStatus.text = if (items.isEmpty()) {
                        "暂未发现局域网分享文件 (确保在同一 Wi-Fi)"
                    } else {
                        "发现 ${items.size} 个可下载文件 (共 ${Protocol.formatSize(total)})"
                    }
                }
            }
            svc.setPeerCountListener { count ->
                runOnUiThread {
                    tvOnlinePeers.text = "在线节点: $count"
                }
            }
            svc.setChatListener { msgs ->
                runOnUiThread {
                    chatAdapter.submit(msgs)
                    tvChatEmpty.visibility = if (msgs.isEmpty()) View.VISIBLE else View.GONE
                    tvChatStatus.text = "共 ${msgs.size} 条消息 · 只要任意一人在线，历史记录自动同步"
                    btnTabChat.text = "局域网聊天 (${msgs.size})"
                    if (msgs.isNotEmpty()) {
                        rvChat.scrollToPosition(msgs.size - 1)
                    }
                }
            }
            refreshSharedList()
            flushPendingIncomingShare()
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            bound = false
            shareService = null
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        WindowCompat.getInsetsController(window, window.decorView).isAppearanceLightStatusBars = false
        val rootContainer = findViewById<View>(R.id.rootContainer)
        val basePad = (14 * resources.displayMetrics.density).toInt()
        ViewCompat.setOnApplyWindowInsetsListener(rootContainer) { v, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            val ime = insets.getInsets(WindowInsetsCompat.Type.ime())
            v.setPadding(
                basePad + bars.left,
                basePad + bars.top,
                basePad + bars.right,
                basePad + maxOf(bars.bottom, ime.bottom)
            )
            if (ime.bottom > 0 && layoutChat.visibility == View.VISIBLE && chatAdapter.itemCount > 0) {
                rvChat.post {
                    if (chatAdapter.itemCount > 0) {
                        rvChat.scrollToPosition(chatAdapter.itemCount - 1)
                    }
                }
            }
            insets
        }

        tvShareStatus = findViewById(R.id.tvShareStatus)
        tvRemoteStatus = findViewById(R.id.tvRemoteStatus)
        tvShareEmpty = findViewById(R.id.tvShareEmpty)
        tvRemoteEmpty = findViewById(R.id.tvRemoteEmpty)
        tvSpeed = findViewById(R.id.tvSpeed)
        tvProgressPct = findViewById(R.id.tvProgressPct)
        progressBar = findViewById(R.id.progressBar)
        btnCancelDownload = findViewById(R.id.btnCancelDownload)
        rvShared = findViewById(R.id.rvShared)
        rvRemote = findViewById(R.id.rvRemote)

        btnTabFiles = findViewById(R.id.btnTabFiles)
        btnTabChat = findViewById(R.id.btnTabChat)
        layoutFiles = findViewById(R.id.layoutFiles)
        layoutChat = findViewById(R.id.layoutChat)
        tvOnlinePeers = findViewById(R.id.tvOnlinePeers)
        tvChatStatus = findViewById(R.id.tvChatStatus)
        tvChatEmpty = findViewById(R.id.tvChatEmpty)
        etNickname = findViewById(R.id.etNickname)
        etChatInput = findViewById(R.id.etChatInput)
        btnSendChat = findViewById(R.id.btnSendChat)
        rvChat = findViewById(R.id.rvChat)

        btnTabFiles.setOnClickListener { switchTab(showChat = false) }
        btnTabChat.setOnClickListener { switchTab(showChat = true) }

        btnSendChat.setOnClickListener { sendChatFromUi() }
        etChatInput.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_SEND) {
                sendChatFromUi()
                true
            } else {
                false
            }
        }

        btnCancelDownload.setOnClickListener {
            downloadQueue.clear()
            queuedKeys.clear()
            downloadJob?.cancel()
            remoteAdapter.notifyDataSetChanged()
        }

        rvShared.layoutManager = LinearLayoutManager(this)
        rvShared.adapter = sharedAdapter

        rvRemote.layoutManager = LinearLayoutManager(this)
        rvRemote.adapter = remoteAdapter

        rvChat.layoutManager = LinearLayoutManager(this).apply { stackFromEnd = true }
        rvChat.adapter = chatAdapter

        findViewById<Button>(R.id.btnAddPhotos).setOnClickListener {
            pickPhotosLauncher.launch(
                PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageAndVideo)
            )
        }
        findViewById<Button>(R.id.btnAddFiles).setOnClickListener {
            pickFilesLauncher.launch(arrayOf("*/*"))
        }
        findViewById<Button>(R.id.btnPasteShare).setOnClickListener {
            pasteFromClipboard()
        }
        findViewById<Button>(R.id.btnClearShare).setOnClickListener {
            shareService?.clearSharedFiles()
            refreshSharedList()
        }
        findViewById<Button>(R.id.btnRefresh).setOnClickListener {
            shareService?.discovery?.sendDiscoverProbe()
            Toast.makeText(this, "已发送局域网探测刷新", Toast.LENGTH_SHORT).show()
        }
        findViewById<Button>(R.id.btnDownloadAll).setOnClickListener {
            if (currentRemoteItems.isEmpty()) {
                Toast.makeText(this, "暂无可下载文件", Toast.LENGTH_SHORT).show()
            } else {
                enqueueDownloads(currentRemoteItems)
            }
        }

        findViewById<Button>(R.id.btnDownloadDir).setOnClickListener {
            pickDownloadDirLauncher.launch(customTreeUri)
        }

        val savedTree = getSharedPreferences("lan_share_prefs", Context.MODE_PRIVATE)
            .getString("custom_download_tree_uri", null)
        if (!savedTree.isNullOrEmpty()) {
            try {
                customTreeUri = Uri.parse(savedTree)
            } catch (_: Throwable) {
            }
        }
        updateDownloadDirStatus()

        requestNeededPermissions()

        val svcIntent = Intent(this, ShareService::class.java)
        ContextCompat.startForegroundService(this, svcIntent)
        bindService(svcIntent, serviceConn, Context.BIND_AUTO_CREATE)
        handleIncomingShareIntent(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingShareIntent(intent)
    }

    private fun handleIncomingShareIntent(intent: Intent?) {
        if (intent == null) return
        val action = intent.action
        if (action != Intent.ACTION_SEND && action != Intent.ACTION_SEND_MULTIPLE) return

        val uris = ArrayList<Uri>()
        if (action == Intent.ACTION_SEND) {
            @Suppress("DEPRECATION")
            val single: Uri? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                intent.getParcelableExtra(Intent.EXTRA_STREAM)
            }
            if (single != null) uris.add(single)
        } else {
            @Suppress("DEPRECATION")
            val list: ArrayList<Uri>? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
            }
            if (list != null) uris.addAll(list)
        }

        if (uris.isEmpty() && intent.clipData != null) {
            val cd = intent.clipData!!
            for (i in 0 until cd.itemCount) {
                cd.getItemAt(i).uri?.let { uris.add(it) }
            }
        }

        if (uris.isNotEmpty()) {
            stageAndShareIncomingUris(uris)
            return
        }

        val sharedText = intent.getStringExtra(Intent.EXTRA_TEXT)
        if (!sharedText.isNullOrBlank()) {
            pendingSharedText = sharedText
            flushPendingIncomingShare()
        }
    }

    private fun stageAndShareIncomingUris(uris: List<Uri>) {
        uiScope.launch {
            val staged = withContext(Dispatchers.IO) {
                val out = ArrayList<Uri>()
                val dir = File(cacheDir, "incoming_share")
                if (!dir.exists()) dir.mkdirs()
                for (u in uris) {
                    if (u.scheme == "file") {
                        out.add(u)
                        continue
                    }
                    try {
                        var name = "shared_${System.currentTimeMillis()}"
                        contentResolver.query(u, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                            if (c.moveToFirst()) {
                                val idx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                                if (idx >= 0) {
                                    val n = c.getString(idx)
                                    if (!n.isNullOrBlank()) name = n
                                }
                            }
                        }
                        val safeName = name.replace(Regex("[\\\\/:*?\"<>|]"), "_")
                        var dest = File(dir, safeName)
                        if (dest.exists()) {
                            dest = File(dir, "${System.currentTimeMillis()}_$safeName")
                        }
                        contentResolver.openInputStream(u)?.use { input ->
                            FileOutputStream(dest).use { output ->
                                input.copyTo(output, 262144)
                            }
                        }
                        if (dest.exists() && dest.length() > 0) {
                            out.add(Uri.fromFile(dest))
                        }
                    } catch (_: Throwable) {
                    }
                }
                out
            }
            if (staged.isNotEmpty()) {
                pendingSharedUris.addAll(staged)
                flushPendingIncomingShare()
            }
        }
    }

    private fun flushPendingIncomingShare() {
        val svc = shareService ?: return
        if (pendingSharedUris.isNotEmpty()) {
            val copy = ArrayList(pendingSharedUris)
            pendingSharedUris.clear()
            svc.addSharedUris(copy)
            refreshSharedList()
            switchTab(showChat = false)
            Toast.makeText(this, "已从系统分享加入 ${copy.size} 个文件并开始广播", Toast.LENGTH_SHORT).show()
        }
        val text = pendingSharedText
        if (!text.isNullOrBlank()) {
            pendingSharedText = null
            val nick = etNickname.text?.toString() ?: ""
            svc.sendChatMessage(nick, text)
            switchTab(showChat = true)
            Toast.makeText(this, "已将分享内容发送到局域网聊天", Toast.LENGTH_SHORT).show()
        }
    }

    private fun updateDownloadDirStatus() {
        val label = if (customTreeUri != null) {
            val seg = customTreeUri?.lastPathSegment?.substringAfterLast(':') ?: "自定义目录"
            "自定义目录 ($seg)"
        } else {
            "相册(图片/视频) & Downloads/LanShare"
        }
        tvSpeed.text = "就绪 · 保存至 $label"
    }

    private fun pasteFromClipboard() {
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        val clip = cm?.primaryClip
        if (clip == null || clip.itemCount == 0) {
            Toast.makeText(this, "剪贴板为空", Toast.LENGTH_SHORT).show()
            return
        }
        val uris = ArrayList<Uri>()
        val texts = ArrayList<String>()
        for (i in 0 until clip.itemCount) {
            val item = clip.getItemAt(i)
            if (item.uri != null) {
                uris.add(item.uri)
            } else {
                val t = item.coerceToText(this)?.toString()?.trim()
                if (!t.isNullOrEmpty()) {
                    texts.add(t)
                }
            }
        }
        if (uris.isNotEmpty()) {
            stageAndShareIncomingUris(uris)
            return
        }
        if (texts.isNotEmpty()) {
            val joined = texts.joinToString("\n")
            pendingSharedText = joined
            flushPendingIncomingShare()
            return
        }
        Toast.makeText(this, "剪贴板中没有可分享的图片、文件或文字", Toast.LENGTH_SHORT).show()
    }

    private fun copyChatText(text: String) {
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        cm?.setPrimaryClip(ClipData.newPlainText("LanChat", text))
        Toast.makeText(this, "已复制聊天内容", Toast.LENGTH_SHORT).show()
    }

    private fun switchTab(showChat: Boolean) {
        layoutFiles.visibility = if (showChat) View.GONE else View.VISIBLE
        layoutChat.visibility = if (showChat) View.VISIBLE else View.GONE

        val activeBg = ColorStateList.valueOf(Color.parseColor("#2563EB"))
        val inactiveBg = ColorStateList.valueOf(Color.parseColor("#131B2E"))
        val activeFg = Color.WHITE
        val inactiveFg = Color.parseColor("#94A3B8")

        btnTabFiles.backgroundTintList = if (showChat) inactiveBg else activeBg
        btnTabFiles.setTextColor(if (showChat) inactiveFg else activeFg)
        btnTabChat.backgroundTintList = if (showChat) activeBg else inactiveBg
        btnTabChat.setTextColor(if (showChat) activeFg else inactiveFg)
        if (showChat && chatAdapter.itemCount > 0) {
            rvChat.post {
                if (chatAdapter.itemCount > 0) {
                    rvChat.scrollToPosition(chatAdapter.itemCount - 1)
                }
            }
        }
    }

    private fun sendChatFromUi() {
        val text = etChatInput.text?.toString() ?: ""
        if (text.isBlank()) return
        etChatInput.setText("")
        val nick = etNickname.text?.toString() ?: ""
        shareService?.sendChatMessage(nick, text)
    }

    override fun onDestroy() {
        if (bound) {
            shareService?.setRemoteListener(null)
            shareService?.setPeerCountListener(null)
            shareService?.setChatListener(null)
            unbindService(serviceConn)
            bound = false
        }
        downloadJob?.cancel()
        uiScope.cancel()
        super.onDestroy()
    }

    private fun requestNeededPermissions() {
        val perms = ArrayList<String>()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            perms.add(Manifest.permission.POST_NOTIFICATIONS)
        }
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.P &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED
        ) {
            perms.add(Manifest.permission.WRITE_EXTERNAL_STORAGE)
        }
        if (perms.isNotEmpty()) {
            requestPermLauncher.launch(perms.toTypedArray())
        }
    }

    private fun refreshSharedList() {
        val svc = shareService ?: return
        val list = svc.server.getSnapshot()
        sharedAdapter.submit(list)
        tvShareEmpty.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE
        val total = list.sumOf { it.size }
        tvShareStatus.text = if (list.isEmpty()) {
            "未分享文件 · 端口: ${svc.server.port}"
        } else {
            "正在匿名分享 ${list.size} 个文件 (共 ${Protocol.formatSize(total)}) · 端口: ${svc.server.port}"
        }
    }

    private fun enqueueDownloads(items: List<RemoteFileItem>, forceRedownload: Boolean = false) {
        if (items.isEmpty()) return
        val isRunning = downloadJob?.isActive == true
        if (!isRunning) {
            downloadQueue.clear()
            queuedKeys.clear()
            queueCompletedCount = 0
            queueTotalCount = 0
        }

        var added = 0
        for (item in items) {
            if (queuedKeys.contains(item.uniqueKey)) continue
            if (!forceRedownload && items.size > 1 && downloadedResults.containsKey(item.uniqueKey)) {
                continue
            }
            downloadQueue.addLast(item)
            queuedKeys.add(item.uniqueKey)
            queueTotalCount++
            added++
        }

        if (added == 0) {
            val msg = if (items.size > 1 && items.all { downloadedResults.containsKey(it.uniqueKey) }) {
                "全部文件已下载完成 (长按单条按钮可重下)"
            } else {
                "已在下载队列中"
            }
            Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
            return
        }

        remoteAdapter.notifyDataSetChanged()
        if (isRunning) {
            Toast.makeText(
                this,
                "已追加 $added 个文件到队列 (${queueCompletedCount + 1}/$queueTotalCount)",
                Toast.LENGTH_SHORT
            ).show()
            return
        }

        btnCancelDownload.visibility = View.VISIBLE
        tvProgressPct.visibility = View.VISIBLE
        tvProgressPct.text = "0%"

        downloadJob = uiScope.launch {
            var lastSaved: MultiDownloader.DownloadedFileResult? = null
            try {
                while (downloadQueue.isNotEmpty()) {
                    val item = downloadQueue.removeFirst()
                    val currentIndex = queueCompletedCount + 1
                    val saved = withContext(Dispatchers.IO) {
                        MultiDownloader.downloadFile(applicationContext, item, customTreeUri) { done, total, speed ->
                            runOnUiThread {
                                if (isDestroyed) return@runOnUiThread
                                val pct = if (total > 0) minOf(1000L, (done * 1000L) / total).toInt() else 1000
                                progressBar.progress = pct
                                tvProgressPct.text = "${pct / 10}%"
                                tvSpeed.text = "[$currentIndex/$queueTotalCount] ${item.name} — ${Protocol.formatSize(done)} / ${Protocol.formatSize(total)} (${Protocol.formatSpeed(speed)})"
                            }
                        }
                    }
                    queuedKeys.remove(item.uniqueKey)
                    downloadedResults[item.uniqueKey] = saved
                    queueCompletedCount++
                    lastSaved = saved
                    remoteAdapter.notifyItemChangedByKey(item.uniqueKey)
                    tvSpeed.text = "完成: ${saved.displayPath}"
                }
                progressBar.progress = 1000
                tvProgressPct.text = "100%"
                tvSpeed.text = if (queueCompletedCount == 1 && lastSaved != null) {
                    "已保存: ${lastSaved.displayPath}"
                } else if (customTreeUri != null) {
                    "全部完成 ($queueCompletedCount 项) · 已保存至自定义目录"
                } else {
                    "全部完成 ($queueCompletedCount 项) · 图片/视频已直存系统相册"
                }
            } catch (_: CancellationException) {
                progressBar.progress = 0
                tvProgressPct.visibility = View.GONE
                tvSpeed.text = "下载已取消"
            } catch (e: Throwable) {
                progressBar.progress = 0
                tvProgressPct.visibility = View.GONE
                tvSpeed.text = "下载失败: ${e.message}"
            } finally {
                downloadQueue.clear()
                queuedKeys.clear()
                btnCancelDownload.visibility = View.GONE
                remoteAdapter.notifyDataSetChanged()
            }
        }
    }

    private fun openDownloadedFile(res: MultiDownloader.DownloadedFileResult) {
        val uri = res.openUri
        if (uri == null) {
            Toast.makeText(this, "已保存至 ${res.displayPath}", Toast.LENGTH_SHORT).show()
            return
        }
        try {
            val viewIntent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, res.mimeType)
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(Intent.createChooser(viewIntent, "打开文件"))
        } catch (_: Throwable) {
            Toast.makeText(this, "未找到可直接打开此类文件的应用，路径: ${res.displayPath}", Toast.LENGTH_SHORT).show()
        }
    }

    private fun loadThumbnailIfNeeded(item: RemoteFileItem) {
        if (!Protocol.isImageFile(item.name)) return
        if (item.size <= 0L || item.size > 15L * 1024L * 1024L) return
        val key = item.uniqueKey
        if (thumbCache.get(key) != null || !inFlightThumbs.add(key)) return

        uiScope.launch {
            try {
                val bmp = withContext(Dispatchers.IO) {
                    val encodedFid = URLEncoder.encode(item.fid, "UTF-8").replace("+", "%20")
                    val conn = (URL("http://${item.ip}:${item.port}/file/$encodedFid").openConnection() as HttpURLConnection).apply {
                        connectTimeout = 4000
                        readTimeout = 8000
                    }
                    val bytes = conn.inputStream.use { it.readBytes() }
                    val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                    BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
                    if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return@withContext null
                    var sample = 1
                    val targetPx = 144
                    while (bounds.outWidth / (sample * 2) >= targetPx && bounds.outHeight / (sample * 2) >= targetPx) {
                        sample *= 2
                    }
                    val decodeOpts = BitmapFactory.Options().apply {
                        inSampleSize = sample
                        inPreferredConfig = Bitmap.Config.RGB_565
                    }
                    BitmapFactory.decodeByteArray(bytes, 0, bytes.size, decodeOpts)
                }
                if (bmp != null && !isDestroyed) {
                    thumbCache.put(key, bmp)
                    remoteAdapter.notifyItemChangedByKey(key)
                }
            } catch (_: Throwable) {
            } finally {
                inFlightThumbs.remove(key)
            }
        }
    }

    private class SharedAdapter(
        private val onRemove: (String) -> Unit
    ) : RecyclerView.Adapter<SharedAdapter.VH>() {
        private var items: List<SharedFileEntry> = emptyList()

        fun submit(list: List<SharedFileEntry>) {
            items = list
            notifyDataSetChanged()
        }

        class VH(v: View) : RecyclerView.ViewHolder(v) {
            val tvName: TextView = v.findViewById(R.id.tvFileName)
            val tvSize: TextView = v.findViewById(R.id.tvFileSize)
            val btnRemove: Button = v.findViewById(R.id.btnRemove)
        }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
            val v = LayoutInflater.from(parent.context).inflate(R.layout.item_shared_file, parent, false)
            return VH(v)
        }

        override fun onBindViewHolder(holder: VH, position: Int) {
            val item = items[position]
            holder.tvName.text = item.name
            holder.tvSize.text = Protocol.formatSize(item.size)
            holder.btnRemove.setOnClickListener { onRemove(item.fid) }
        }

        override fun getItemCount(): Int = items.size
    }

    private fun showImagePreviewDialog(item: RemoteFileItem) {
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(24, 20, 24, 8)
        }
        val tvStatus = TextView(this).apply {
            text = "正在加载 ${item.name} (${Protocol.formatSize(item.size)})..."
            textSize = 12f
            setTextColor(Color.parseColor("#64748B"))
            setPadding(0, 0, 0, 12)
        }
        val iv = ImageView(this).apply {
            adjustViewBounds = true
            scaleType = ImageView.ScaleType.FIT_CENTER
            val maxH = (resources.displayMetrics.heightPixels * 0.52).toInt()
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                maxH
            )
            setBackgroundColor(Color.parseColor("#0F172A"))
        }
        container.addView(tvStatus)
        container.addView(iv)

        var loadedBytes: ByteArray? = null
        val dialog = AlertDialog.Builder(this)
            .setTitle(item.name)
            .setView(container)
            .setPositiveButton("复制图片") { _, _ ->
                val bytes = loadedBytes
                if (bytes == null) {
                    Toast.makeText(this, "图片尚未加载完成", Toast.LENGTH_SHORT).show()
                } else {
                    copyImageBytesToClipboard(item.name, bytes)
                }
            }
            .setNeutralButton("存入相册") { _, _ ->
                enqueueDownloads(listOf(item), forceRedownload = true)
            }
            .setNegativeButton("关闭", null)
            .create()

        dialog.show()
        val copyBtn = dialog.getButton(AlertDialog.BUTTON_POSITIVE)
        copyBtn.isEnabled = false

        uiScope.launch {
            try {
                val pair = withContext(Dispatchers.IO) {
                    val encodedFid = URLEncoder.encode(item.fid, "UTF-8")
                    val conn = (URL("http://${item.ip}:${item.port}/file/$encodedFid").openConnection() as HttpURLConnection).apply {
                        connectTimeout = 8000
                        readTimeout = 15000
                    }
                    conn.inputStream.use { input ->
                        val bytes = input.readBytes()
                        val bmp = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                            ?: throw IllegalStateException("无法解码图片")
                        Pair(bytes, bmp)
                    }
                }
                if (dialog.isShowing && !isDestroyed) {
                    loadedBytes = pair.first
                    iv.setImageBitmap(pair.second)
                    tvStatus.text = "${pair.second.width}×${pair.second.height} · ${Protocol.formatSize(item.size)}"
                    copyBtn.isEnabled = true
                }
            } catch (e: Throwable) {
                if (dialog.isShowing && !isDestroyed) {
                    tvStatus.text = "加载失败: ${e.message}"
                }
            }
        }
    }

    private fun copyImageBytesToClipboard(fileName: String, bytes: ByteArray) {
        try {
            val dir = File(cacheDir, "preview")
            if (!dir.exists()) dir.mkdirs()
            dir.listFiles()?.forEach { it.delete() }
            val ext = fileName.substringAfterLast('.', "jpg").lowercase()
            val outFile = File(dir, "clip_${System.currentTimeMillis()}.$ext")
            FileOutputStream(outFile).use { it.write(bytes) }
            val uri = FileProvider.getUriForFile(this, "${packageName}.fileprovider", outFile)
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            cm.setPrimaryClip(ClipData.newUri(contentResolver, "image", uri))
            Toast.makeText(this, "已复制图片到剪贴板", Toast.LENGTH_SHORT).show()
        } catch (e: Throwable) {
            Toast.makeText(this, "复制失败: ${e.message}", Toast.LENGTH_SHORT).show()
        }
    }

    private class RemoteAdapter(
        private val onPreview: (RemoteFileItem) -> Unit,
        private val onPrimaryAction: (RemoteFileItem) -> Unit,
        private val onRedownload: (RemoteFileItem) -> Unit,
        private val getDownloaded: (String) -> MultiDownloader.DownloadedFileResult?,
        private val isQueued: (String) -> Boolean,
        private val getThumb: (String) -> Bitmap?,
        private val requestThumb: (RemoteFileItem) -> Unit
    ) : RecyclerView.Adapter<RemoteAdapter.VH>() {
        private var items: List<RemoteFileItem> = emptyList()

        fun submit(list: List<RemoteFileItem>) {
            items = list
            notifyDataSetChanged()
        }

        fun notifyItemChangedByKey(uniqueKey: String) {
            val idx = items.indexOfFirst { it.uniqueKey == uniqueKey }
            if (idx >= 0) notifyItemChanged(idx)
        }

        class VH(v: View) : RecyclerView.ViewHolder(v) {
            val ivThumb: ImageView = v.findViewById(R.id.ivRemoteThumb)
            val tvName: TextView = v.findViewById(R.id.tvRemoteName)
            val tvMeta: TextView = v.findViewById(R.id.tvRemoteMeta)
            val btnPreview: Button = v.findViewById(R.id.btnPreview)
            val btnDownload: Button = v.findViewById(R.id.btnDownload)

            init {
                val radiusPx = 8f * v.resources.displayMetrics.density
                ivThumb.outlineProvider = object : ViewOutlineProvider() {
                    override fun getOutline(view: View, outline: Outline) {
                        outline.setRoundRect(0, 0, view.width, view.height, radiusPx)
                    }
                }
                ivThumb.clipToOutline = true
            }
        }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
            val v = LayoutInflater.from(parent.context).inflate(R.layout.item_lan_file, parent, false)
            return VH(v)
        }

        override fun onBindViewHolder(holder: VH, position: Int) {
            val item = items[position]
            val key = item.uniqueKey
            val downloaded = getDownloaded(key)
            val queued = isQueued(key)

            holder.tvName.text = item.name
            holder.tvMeta.text = when {
                queued -> "${Protocol.formatSize(item.size)} · 队列中"
                downloaded != null -> "${Protocol.formatSize(item.size)} · 已保存 (长按重下)"
                else -> Protocol.formatSize(item.size)
            }

            if (Protocol.isImageFile(item.name)) {
                holder.btnPreview.visibility = View.VISIBLE
                holder.btnPreview.setOnClickListener { onPreview(item) }
                holder.ivThumb.visibility = View.VISIBLE
                holder.ivThumb.setOnClickListener { onPreview(item) }
                val cached = getThumb(key)
                if (cached != null) {
                    holder.ivThumb.setImageBitmap(cached)
                } else {
                    holder.ivThumb.setImageDrawable(null)
                    requestThumb(item)
                }
            } else {
                holder.btnPreview.visibility = View.GONE
                holder.ivThumb.visibility = View.GONE
                holder.ivThumb.setImageDrawable(null)
            }

            when {
                queued -> {
                    holder.btnDownload.text = "排队"
                    holder.btnDownload.backgroundTintList = ColorStateList.valueOf(Color.parseColor("#475569"))
                }
                downloaded != null -> {
                    holder.btnDownload.text = "打开"
                    holder.btnDownload.backgroundTintList = ColorStateList.valueOf(Color.parseColor("#0284C7"))
                }
                else -> {
                    holder.btnDownload.text = "下载"
                    holder.btnDownload.backgroundTintList = ColorStateList.valueOf(Color.parseColor("#10B981"))
                }
            }
            holder.btnDownload.setOnClickListener { onPrimaryAction(item) }
            holder.btnDownload.setOnLongClickListener {
                onRedownload(item)
                true
            }
        }

        override fun getItemCount(): Int = items.size
    }

    private class ChatAdapter(
        private val onCopy: (String) -> Unit
    ) : RecyclerView.Adapter<ChatAdapter.VH>() {
        var selfNodeId: String = ""
        private var items: List<ChatMessage> = emptyList()
        private val timeFmt = SimpleDateFormat("HH:mm:ss", Locale.getDefault())

        fun submit(list: List<ChatMessage>) {
            items = list
            notifyDataSetChanged()
        }

        class VH(v: View) : RecyclerView.ViewHolder(v) {
            val tvMeta: TextView = v.findViewById(R.id.tvChatMeta)
            val tvBody: TextView = v.findViewById(R.id.tvChatBody)
            val btnCopy: TextView = v.findViewById(R.id.btnCopyChat)
        }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
            val v = LayoutInflater.from(parent.context).inflate(R.layout.item_chat_message, parent, false)
            return VH(v)
        }

        override fun onBindViewHolder(holder: VH, position: Int) {
            val msg = items[position]
            val isSelf = msg.senderId == selfNodeId && selfNodeId.isNotEmpty()
            val timeStr = timeFmt.format(Date(msg.ts))
            holder.tvMeta.text = if (isSelf) "[$timeStr] ${msg.senderName} (我)" else "[$timeStr] ${msg.senderName}"
            holder.tvMeta.setTextColor(Color.parseColor(if (isSelf) "#059669" else "#2563EB"))
            holder.tvBody.text = msg.text
            holder.btnCopy.setOnClickListener { onCopy(msg.text) }
            holder.itemView.setOnLongClickListener {
                onCopy(msg.text)
                true
            }
        }

        override fun getItemCount(): Int = items.size
    }
}
