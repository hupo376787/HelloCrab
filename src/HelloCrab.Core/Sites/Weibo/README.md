# 微博作者主页解析

支持 UID 主页（如 `https://weibo.com/u/7297202749`）和昵称主页（如
`https://weibo.com/n/TENMILES7`）。昵称地址的作者 UID 仍以作品接口中的
`uid` 和作者字段为准，下载目录及历史记录继续按 UID 识别作者。

`WeiboSiteAdapter` 监听作者主页滚动时产生的：

```text
https://weibo.com/ajax/statuses/mymblog?uid={UID}&page={page}&feature=0
```

解析规则：

- 作者：`data.list[].user.idstr / screen_name / avatar_hd`
- 作品 ID：`data.list[].idstr`
- 标题：优先 `text_raw`
- 时间：`created_at`
- 图集顺序：`pic_ids[]`
- 原图地址：`pic_infos[picId].largest.url`
- 分页标识：`data.since_id`

仅解析当前微博自身的 `pic_infos`，不会递归下载 `retweeted_status` 中其他作者的媒体。

- `pic_infos[picId].type == "livephoto"` 时，除最高质量静态图外还会解析同级 `video` 动态资源；仅在“下载Live图”开启时额外保存。
