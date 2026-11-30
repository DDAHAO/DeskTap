package com.desktap.app.core.net

/** 协议层异常（携带协议错误码，便于 UI 定向提示） */
class PcException(
    val code: String,
    override val message: String,
    val httpStatus: Int = 0,
) : Exception(message)

/** 连接层异常（网络不通 / 超时 / 证书不匹配） */
class PcNetworkException(override val message: String, cause: Throwable? = null) :
    Exception(message, cause)
