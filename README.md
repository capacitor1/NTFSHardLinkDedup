# NTFSHardLinkDedup

<p align="center">
  <img src="Img/icon.png" alt="icon" width="120" />
</p>

一款适用于NTFS文件系统的硬链接文件查重工具，在不改变文件夹结构的情况下节省大量磁盘空间。

A hard link file deduplication tool for NTFS file systems, saving a significant amount of disk space without altering the folder structure.

<p align="center">
  <img src="Img/scrshot.png" alt="screenshot" style="max-width:100%;width:900px;" />
</p>

***

> [!NOTE]  
> 此项目的大多数代码由ChatGPT和DeepSeek-v4~~大肥鱼~~编写、后期人工检查合并。

> [!NOTE]  
> Most of the code for this project was written by ChatGPT and then manually reviewed and merged later.

## 功能/Features

- 扫盘/读取文件夹：使用NTFS `$MFT` 原始数据直接解析，**速度极快，** *在一块满的20TB机械硬盘中，15s即可扫完。*

  - 同时兼容普通扫盘和MFT两种模式，MFT需要管理员模式重启。

  - 两种模式共享同一套结果接口和系统文件过滤规则；**自动过滤系统文件如$RECYCLE.BIN**以避免出现意外错误。

  - 自动跳过符号链接、目录联接（ReparsePoint），避免递归环和误替换链接。

- 校验和硬链接创建：使用SHA-256完整校验，并根据目标文件**已有硬链接数**动态分组，遵守 NTFS 单文件 1024 链接上限。

  - 支持自动保护系统文件（如desktop.ini），自动跳过空文件。

  - 可在 `Operations` 菜单关闭“Protect system files”，关闭后会清除 SYSTEM 属性再替换。

  - 自动修复只读的文件和隐藏的文件。

  - 替换现有文件时使用“临时硬链接 + 原子替换”，创建失败不会丢失原文件。

- HashList保存和搜索

  - 支持以较高性能的搜索显示和列表排序，*实测2 000 000项目全部加载显示仅需2s，且后续无卡顿。*

  - **搜索结果不设上限**，完整返回所有匹配项；排序在后台执行，并提供可取消的遮罩进度提示。

  - 支持搜索模式按钮循环切换：`C` = 区分大小写的普通子串匹配，`*` = 通配符，`R` = 正则表达式。

  - 搜索语法：空格 = AND，`|` = OR（OR 优先于空格 AND），括号改变优先级，英文引号内视为整体。支持 `size:`、`path:`、`name:`、`hash:`、`type:file`、`type:dir` 字段。

  - 支持自动读取已有列表并追加新文件。

***

- Disk Scan/Folder Read: Directly parses raw data using NTFS `$MFT`, **extremely fast**. *On a full 20TB hard drive, it only takes 15 seconds to scan.*

  - Compatible with both regular disk scan and MFT modes. MFT requires administrator mode restart.

  - Both modes share the same result interface and system-file filter; **automatically filters system files such as $RECYCLE.BIN** to avoid unexpected errors.

  - Symbolic links and directory junctions (ReparsePoint) are skipped to avoid recursion cycles and accidental link replacement.

- Verification and Hard Link Creation: Uses full SHA-256 verification and groups files based on each file's **existing hard link count**, respecting the NTFS 1024-links-per-file limit.

  - Supports automatic protection of system files (such as desktop.ini) and automatically skips empty files.

  - The `Operations` menu can disable "Protect system files"; when disabled, the SYSTEM attribute is cleared before replacement.

  - Automatically repairs read-only and hidden files.

  - Existing files are replaced using a temporary hard link plus an atomic move; a failed creation does not delete the old file.

- HashList Saving and Search

  - Supports high-performance search display and list sorting. *In actual testing, loading and displaying all 2,000,000 items took only 2 seconds, with no subsequent lag.*

  - **No result cap**: all matches are returned. Sorting runs in the background with a cancellable progress overlay.

  - Search mode button cycles `C` (case-sensitive substring), `*` (wildcard), and `R` (regex).

  - Syntax: space = AND, `|` = OR (OR binds tighter than space-AND), parentheses change precedence, and English quotes group text. Fields: `size:`, `path:`, `name:`, `hash:`, `type:file`, `type:dir`.

  - Supports automatically reading existing lists and appending new files.

## 注意事项/Notes

- 仅支持NTFS文件系统，其他文件系统尝试启动会输出错误。

- HashList的二次加载：目前不支持校验文件是否一致，故用户需要自行确保前后两次运行的根目录一致，且文件未被修改！

- **建议配合`diskpart`的`readonly`属性设置使用，在处理完毕后进行只读锁，避免文件被改导致HASH失效！**

- 本程序可执行文件、HashList 文件及临时文件**不应位于被扫描根目录内**。程序会给出警告，但不会强制阻止；由此产生的后果由用户自行承担。

- HashList（`.hlf`）格式保持 v2 不变，旧文件可直接读取。搜索功能的变化只影响读取后的查询/显示，不影响文件格式。

- `.hlf` 文件关联不再每次启动强制写入：仅当注册表完全未注册过时自动注册一次，也可通过 `Operations -> Register .hlf association` 手动注册/修复。

***

- Only supports NTFS file systems. Attempting to start on other file systems will result in an error.

- Secondary loading of HashList: Currently, file consistency verification is not supported. Therefore, users need to ensure that the root directory is the same for both runs and that the files have not been modified!

- **It is recommended to use this in conjunction with the `diskpart`'s `readonly` property to apply a read-only lock after processing, preventing file modification from invalidating the HASH!**

- The executable, HashList files, and temporary files **should not be located inside the scanned root**. The program warns but does not forcibly prevent this; the user assumes the consequences.

- The HashList (`.hlf`) format remains v2; old files are readable. Search changes only affect query/display after loading, not the file format.

- `.hlf` association is no longer rewritten on every startup: it is auto-registered once only when completely unregistered, and can be manually registered/repaired via `Operations -> Register .hlf association`.
