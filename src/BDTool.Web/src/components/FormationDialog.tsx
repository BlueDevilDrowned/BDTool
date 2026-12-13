import type { ComponentProps } from 'react'
import { WorkflowDialog } from './WorkflowDialog'

export function FormationDialog(props: ComponentProps<typeof WorkflowDialog>) {
  return (
    <WorkflowDialog
      {...props}
      title={props.title ?? '编队'}
      initialMode={props.initialMode ?? (props.initialEditRunId ? 'existing' : 'new')}
    />
  )
}
