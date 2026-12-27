// AppUpdate 的 WebGL 部分：要新版本、新内容时刷新页面（网页每次打开都拿服务器上最新的构建和 catalog）。
mergeInto(LibraryManager.library, {
  JunoFrameworkAppUpdate_Reload: function () {
    window.location.reload();
  }
});
