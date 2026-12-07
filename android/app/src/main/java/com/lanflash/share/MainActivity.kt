package com.lanflash.share

import android.Manifest
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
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

    private val sharedAdapter = SharedAdapter { fid ->
        shareService?.removeSharedFile(fid)
        refreshSharedList()
    }
    private val remoteAdapter = RemoteAdapter { item ->
        startDownload(listOf(item))
    }

    private var shareService: ShareService? = null
    private var bound = false
    private val uiScope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var downloadJob: Job? = null
    private var currentRemoteItems: List<RemoteFileItem> = emptyList()

    private val pickFilesLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isNotEmpty()) {
            for (u in uris) {
                try {
                    contentResolver.takePersistableUriPermission(
                        u,
                        Intent.FLAG_GRANT_READ_URI_PERMISSION
                    )
                } catch (_: Throwable) {
                }
            }
            shareService?.addSharedUris(uris)
            refreshSharedList()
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
            refreshSharedList()
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            bound = false
            shareService = null
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        WindowCompat.getInsetsController(window, window.decorView).isAppearanceLightStatusBars = true
        val rootContainer = findViewById<View>(R.id.rootContainer)
        val basePad = (14 * resources.displayMetrics.density).toInt()
        ViewCompat.setOnApplyWindowInsetsListener(rootContainer) { v, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            v.setPadding(
                basePad + bars.left,
                basePad + bars.top,
                basePad + bars.right,
                basePad + bars.bottom
            )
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

        btnCancelDownload.setOnClickListener {
            downloadJob?.cancel()
        }

        rvShared.layoutManager = LinearLayoutManager(this)
        rvShared.adapter = sharedAdapter

        rvRemote.layoutManager = LinearLayoutManager(this)
        rvRemote.adapter = remoteAdapter

        findViewById<Button>(R.id.btnAddFiles).setOnClickListener {
            pickFilesLauncher.launch(arrayOf("*/*"))
        }
        findViewById<Button>(R.id.btnClearShare).setOnClickListener {
            shareService?.clearSharedFiles()
            refreshSharedList()
        }
        findViewById<Button>(R.id.btnRefresh).setOnClickListener {
            shareService?.discovery?.sendDiscoverProbe()
        }
        findViewById<Button>(R.id.btnDownloadAll).setOnClickListener {
            if (currentRemoteItems.isEmpty()) {
                Toast.makeText(this, "暂无可下载文件", Toast.LENGTH_SHORT).show()
            } else {
                startDownload(currentRemoteItems)
            }
        }

        requestNeededPermissions()

        val svcIntent = Intent(this, ShareService::class.java)
        ContextCompat.startForegroundService(this, svcIntent)
        bindService(svcIntent, serviceConn, Context.BIND_AUTO_CREATE)
    }

    override fun onDestroy() {
        if (bound) {
            shareService?.setRemoteListener(null)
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

    private fun startDownload(queue: List<RemoteFileItem>) {
        if (downloadJob?.isActive == true) {
            Toast.makeText(this, "正在下载中，请稍候", Toast.LENGTH_SHORT).show()
            return
        }
        btnCancelDownload.visibility = View.VISIBLE
        tvProgressPct.visibility = View.VISIBLE
        tvProgressPct.text = "0%"
        downloadJob = uiScope.launch {
            try {
                for ((idx, item) in queue.withIndex()) {
                    val saved = withContext(Dispatchers.IO) {
                        MultiDownloader.downloadFile(applicationContext, item) { done, total, speed ->
                            runOnUiThread {
                                if (isDestroyed) return@runOnUiThread
                                val pct = if (total > 0) minOf(1000L, (done * 1000L) / total).toInt() else 1000
                                progressBar.progress = pct
                                tvProgressPct.text = "${pct / 10}%"
                                tvSpeed.text = "[${idx + 1}/${queue.size}] ${item.name} — ${Protocol.formatSize(done)} / ${Protocol.formatSize(total)} (${Protocol.formatSpeed(speed)})"
                            }
                        }
                    }
                    tvSpeed.text = "完成: $saved"
                }
                progressBar.progress = 1000
                tvProgressPct.text = "100%"
                tvSpeed.text = "全部下载完成！已保存至 Downloads/LanShare"
            } catch (_: CancellationException) {
                progressBar.progress = 0
                tvProgressPct.visibility = View.GONE
                tvSpeed.text = "下载已取消"
            } catch (e: Throwable) {
                progressBar.progress = 0
                tvProgressPct.visibility = View.GONE
                tvSpeed.text = "下载失败: ${e.message}"
            } finally {
                btnCancelDownload.visibility = View.GONE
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

    private class RemoteAdapter(
        private val onDownload: (RemoteFileItem) -> Unit
    ) : RecyclerView.Adapter<RemoteAdapter.VH>() {
        private var items: List<RemoteFileItem> = emptyList()

        fun submit(list: List<RemoteFileItem>) {
            items = list
            notifyDataSetChanged()
        }

        class VH(v: View) : RecyclerView.ViewHolder(v) {
            val tvName: TextView = v.findViewById(R.id.tvRemoteName)
            val tvMeta: TextView = v.findViewById(R.id.tvRemoteMeta)
            val btnDownload: Button = v.findViewById(R.id.btnDownload)
        }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
            val v = LayoutInflater.from(parent.context).inflate(R.layout.item_lan_file, parent, false)
            return VH(v)
        }

        override fun onBindViewHolder(holder: VH, position: Int) {
            val item = items[position]
            holder.tvName.text = item.name
            holder.tvMeta.text = "${Protocol.formatSize(item.size)} · ${item.ip}:${item.port}"
            holder.btnDownload.setOnClickListener { onDownload(item) }
        }

        override fun getItemCount(): Int = items.size
    }
}
