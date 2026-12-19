//! Small BPMN/DMN models used by the unit tests, the integration tests and the
//! throughput measurement. Each uses the Zeebe (Camunda 8) extension elements a
//! real model would.

/// Wraps process XML in a `definitions` element with the BPMN and Zeebe
/// namespaces.
#[macro_export]
macro_rules! bpmn_definitions {
    ($body:expr) => {
        concat!(
            r#"<?xml version="1.0" encoding="UTF-8"?>
<bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                  xmlns:zeebe="http://camunda.org/schema/zeebe/1.0"
                  id="defs" targetNamespace="http://example.com/bpmn">"#,
            $body,
            "</bpmn:definitions>"
        )
    };
}

/// start -> service task (`charge`, with headers) -> end.
pub const ONE_TASK: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="order" name="Order" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:serviceTask id="charge" name="Charge card">
      <bpmn:extensionElements>
        <zeebe:taskDefinition type="charge" retries="3" />
        <zeebe:taskHeaders>
          <zeebe:header key="currency" value="EUR" />
        </zeebe:taskHeaders>
      </bpmn:extensionElements>
    </bpmn:serviceTask>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="charge" />
    <bpmn:sequenceFlow id="f2" sourceRef="charge" targetRef="end" />
  </bpmn:process>"#
);

/// start -> user task (`review`, candidate group `managers`) -> end.
pub const USER_TASK: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="approval" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:userTask id="review" name="Review request">
      <bpmn:extensionElements>
        <zeebe:userTask />
        <zeebe:assignmentDefinition candidateGroups="managers" />
        <zeebe:ioMapping>
          <zeebe:input source="=amount * 2" target="doubled" />
        </zeebe:ioMapping>
      </bpmn:extensionElements>
    </bpmn:userTask>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="review" />
    <bpmn:sequenceFlow id="f2" sourceRef="review" targetRef="end" />
  </bpmn:process>"#
);

/// start -> message catch (`payment-received`, correlated on `orderId`) -> end.
pub const MESSAGE_CATCH: &str = bpmn_definitions!(
    r#"
  <bpmn:message id="msg" name="payment-received">
    <bpmn:extensionElements>
      <zeebe:subscription correlationKey="=orderId" />
    </bpmn:extensionElements>
  </bpmn:message>
  <bpmn:process id="payment" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:intermediateCatchEvent id="wait">
      <bpmn:messageEventDefinition messageRef="msg" />
    </bpmn:intermediateCatchEvent>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="wait" />
    <bpmn:sequenceFlow id="f2" sourceRef="wait" targetRef="end" />
  </bpmn:process>"#
);

/// A service task (`work`) with an interrupting one-minute timer boundary.
pub const TIMER_BOUNDARY: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="deadline" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:serviceTask id="work">
      <bpmn:extensionElements>
        <zeebe:taskDefinition type="work" />
      </bpmn:extensionElements>
    </bpmn:serviceTask>
    <bpmn:boundaryEvent id="timeout" attachedToRef="work">
      <bpmn:timerEventDefinition>
        <bpmn:timeDuration>PT1M</bpmn:timeDuration>
      </bpmn:timerEventDefinition>
    </bpmn:boundaryEvent>
    <bpmn:endEvent id="done" />
    <bpmn:endEvent id="timedOut" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="work" />
    <bpmn:sequenceFlow id="f2" sourceRef="work" targetRef="done" />
    <bpmn:sequenceFlow id="f3" sourceRef="timeout" targetRef="timedOut" />
  </bpmn:process>"#
);

/// A service task (`pay`) with an error boundary catching `PAYMENT_FAILED`.
pub const ERROR_BOUNDARY: &str = bpmn_definitions!(
    r#"
  <bpmn:error id="err" name="Payment failed" errorCode="PAYMENT_FAILED" />
  <bpmn:process id="checkout" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:serviceTask id="pay">
      <bpmn:extensionElements>
        <zeebe:taskDefinition type="pay" retries="2" />
      </bpmn:extensionElements>
    </bpmn:serviceTask>
    <bpmn:boundaryEvent id="onError" attachedToRef="pay">
      <bpmn:errorEventDefinition errorRef="err" />
    </bpmn:boundaryEvent>
    <bpmn:endEvent id="paid" />
    <bpmn:endEvent id="failed" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="pay" />
    <bpmn:sequenceFlow id="f2" sourceRef="pay" targetRef="paid" />
    <bpmn:sequenceFlow id="f3" sourceRef="onError" targetRef="failed" />
  </bpmn:process>"#
);

/// Parallel fork into two service tasks (`a`, `b`) and a join.
pub const PARALLEL: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="parallel" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:parallelGateway id="fork" />
    <bpmn:serviceTask id="taskA">
      <bpmn:extensionElements><zeebe:taskDefinition type="a" /></bpmn:extensionElements>
    </bpmn:serviceTask>
    <bpmn:serviceTask id="taskB">
      <bpmn:extensionElements><zeebe:taskDefinition type="b" /></bpmn:extensionElements>
    </bpmn:serviceTask>
    <bpmn:parallelGateway id="join" />
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="fork" />
    <bpmn:sequenceFlow id="f2" sourceRef="fork" targetRef="taskA" />
    <bpmn:sequenceFlow id="f3" sourceRef="fork" targetRef="taskB" />
    <bpmn:sequenceFlow id="f4" sourceRef="taskA" targetRef="join" />
    <bpmn:sequenceFlow id="f5" sourceRef="taskB" targetRef="join" />
    <bpmn:sequenceFlow id="f6" sourceRef="join" targetRef="end" />
  </bpmn:process>"#
);

/// A parallel multi-instance service task (`item`) over `items`, collecting
/// `result` into `results`.
pub const MULTI_INSTANCE: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="batch" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:serviceTask id="process-item">
      <bpmn:extensionElements><zeebe:taskDefinition type="item" /></bpmn:extensionElements>
      <bpmn:multiInstanceLoopCharacteristics>
        <bpmn:extensionElements>
          <zeebe:loopCharacteristics inputCollection="=items" inputElement="item"
                                     outputCollection="results" outputElement="=result" />
        </bpmn:extensionElements>
      </bpmn:multiInstanceLoopCharacteristics>
    </bpmn:serviceTask>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="process-item" />
    <bpmn:sequenceFlow id="f2" sourceRef="process-item" targetRef="end" />
  </bpmn:process>"#
);

/// start -> signal catch (`go`) -> end.
pub const SIGNAL_CATCH: &str = bpmn_definitions!(
    r#"
  <bpmn:signal id="sig" name="go" />
  <bpmn:process id="signalled" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:intermediateCatchEvent id="wait">
      <bpmn:signalEventDefinition signalRef="sig" />
    </bpmn:intermediateCatchEvent>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="wait" />
    <bpmn:sequenceFlow id="f2" sourceRef="wait" targetRef="end" />
  </bpmn:process>"#
);

/// An embedded sub-process holding a service task (`inner`).
pub const SUB_PROCESS: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="nested" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:subProcess id="sub">
      <bpmn:startEvent id="subStart" />
      <bpmn:serviceTask id="innerTask">
        <bpmn:extensionElements><zeebe:taskDefinition type="inner" /></bpmn:extensionElements>
      </bpmn:serviceTask>
      <bpmn:endEvent id="subEnd" />
      <bpmn:sequenceFlow id="s1" sourceRef="subStart" targetRef="innerTask" />
      <bpmn:sequenceFlow id="s2" sourceRef="innerTask" targetRef="subEnd" />
    </bpmn:subProcess>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="sub" />
    <bpmn:sequenceFlow id="f2" sourceRef="sub" targetRef="end" />
  </bpmn:process>"#
);

/// An exclusive gateway on `approved` with no default flow (an instance
/// without a matching condition raises an incident).
pub const GATEWAY: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="route" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:exclusiveGateway id="decide" />
    <bpmn:endEvent id="yes" />
    <bpmn:endEvent id="no" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="decide" />
    <bpmn:sequenceFlow id="toYes" sourceRef="decide" targetRef="yes">
      <bpmn:conditionExpression>=approved = true</bpmn:conditionExpression>
    </bpmn:sequenceFlow>
    <bpmn:sequenceFlow id="toNo" sourceRef="decide" targetRef="no">
      <bpmn:conditionExpression>=approved = false</bpmn:conditionExpression>
    </bpmn:sequenceFlow>
  </bpmn:process>"#
);

/// A decision table `risk` on `amount` with output `level`.
pub const RISK_DMN: &str = r#"<?xml version="1.0" encoding="UTF-8"?>
<definitions xmlns="https://www.omg.org/spec/DMN/20191111/MODEL/"
             id="risk-drg" name="Risk" namespace="http://camunda.org/schema/1.0/dmn">
  <decision id="risk" name="Risk level">
    <decisionTable id="table" hitPolicy="UNIQUE">
      <input id="in1" label="Amount">
        <inputExpression id="expr1" typeRef="number"><text>amount</text></inputExpression>
      </input>
      <output id="out1" name="level" typeRef="string" />
      <rule id="r1">
        <inputEntry id="ie1"><text>&lt; 1000</text></inputEntry>
        <outputEntry id="oe1"><text>"low"</text></outputEntry>
      </rule>
      <rule id="r2">
        <inputEntry id="ie2"><text>&gt;= 1000</text></inputEntry>
        <outputEntry id="oe2"><text>"high"</text></outputEntry>
      </rule>
    </decisionTable>
  </decision>
</definitions>"#;

/// A business rule task calling the `risk` decision.
pub const BUSINESS_RULE: &str = bpmn_definitions!(
    r#"
  <bpmn:process id="assess" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:businessRuleTask id="rate">
      <bpmn:extensionElements>
        <zeebe:calledDecision decisionId="risk" resultVariable="risk" />
      </bpmn:extensionElements>
    </bpmn:businessRuleTask>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="rate" />
    <bpmn:sequenceFlow id="f2" sourceRef="rate" targetRef="end" />
  </bpmn:process>"#
);
