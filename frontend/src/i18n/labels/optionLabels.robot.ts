// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsRobot: Record<string, Record<string, Record<string, string>>> = {
  'robot.currentPose': {
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
  'robot.executeTarget': {
    'action': {
      'Handshake': '工业握手',
      'Move': '移动',
      'SendTarget': '仅发送目标',
    },
  },
  "robot.guidance2d": {
    "guidanceMode": {
      "EyeInHand": "眼在手上",
      "EyeToHand": "眼在手外",
      "Manual": "手动",
    },
    "poseSource": {
      "EyeToHand": "选项：Eye-to-Hand",
      "EyeInHand": "选项：Eye-in-Hand",
      "Manual": "选项：Manual",
      "RobotFrame": "Resolved Robot 坐标帧",
    },
  },
  'robot.j4TcpCompensation': {
    'angleUnit': {
      'deg': '度',
      'rad': '弧度',
    },
    'compensationMode': {
      'pivotToTcp': 'J4 轴心期望 → TCP 命令',
      'tcpToPivot': 'TCP 期望 → J4 轴心命令',
    },
  },
};
